#nullable enable

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static partial class ReflectionQueryEngine
    {
        const int MaxTypeRows = 100;
        const int MaxWideMemberRows = 200;
        const int MaxCandidates = 25;
        const string ValidModes = "types, classes, structs, enums, interfaces, delegates, members, fields, properties, methods, constructors";

        internal static async Task<BridgeCommandResult> ReflectAsync(string[] args)
        {
            await PrepareIndexAsync();
            if (args.Length < 3 || !string.IsNullOrWhiteSpace(args[1]) || string.IsNullOrWhiteSpace(args[2])
                || !TryParseMode(args[0], out var mode))
                return Reflect(args);

            var query = new MemberQuery(args[2]);
            // Even with a warm index, a .ctor(...) search checks every constructor's parameters.
            if (!query.Text.StartsWith(".ctor(", StringComparison.OrdinalIgnoreCase)
                && HasWideMemberIndexes(mode.MemberKind, query))
                return Reflect(args);

            // Unity 7 needs the main thread for assembly discovery and for paths used by detour diagnostics.
            var index = LoadIndex(out var warning);
            if (mode.Category == ReflectCategory.Types)
                return await Task.Run(() => SearchTypes(index, mode, args[1], args[2], warning));

            var matches = await Task.Run(() => CollectWideMemberMatches(index, mode.MemberKind, query));
            return ReportWideMembers(matches, query, warning);
        }

        internal static BridgeCommandResult Reflect(string[] args)
        {
            var mode = args.Length > 0 ? args[0] : string.Empty;
            var type = args.Length > 1 ? args[1] : string.Empty;
            var member = args.Length > 2 ? args[2] : string.Empty;

            if (!TryParseMode(mode, out var queryMode))
                return BridgeCommandResult.Error(InvalidModeDiagnostic(mode));

            var index = LoadIndex(out var loadWarning);
            return queryMode.Category == ReflectCategory.Types
                ? SearchTypes(index, queryMode, type, member, loadWarning)
                : SearchMembers(index, queryMode, type, member, loadWarning);
        }

        static BridgeCommandResult SearchTypes(
            IReadOnlyList<Type> index,
            ReflectMode mode,
            string typeQuery,
            string memberQuery,
            string loadWarning
        )
        {
            var normalizedType = NormalizeQuery(typeQuery);
            var normalizedMember = new MemberQuery(memberQuery);
            if (normalizedType.Length == 0 && normalizedMember.Text.Length == 0)
                return BridgeCommandResult.Error(
                    "The type modes of `reflect` require `type` or `member`. Examples: "
                    + "`reflect(mode: \"types\", type: \"Camera\")` or `reflect(mode: \"types\", member: \"Awake\")`."
                );

            var typeNameQuery = new TypeNameQuery(normalizedType);
            var declaringTypes = normalizedType.Length == 0 && normalizedMember.Text.Length > 0
                ? FindTypesDeclaringMatchingMember(index, normalizedMember)
                : null;
            var matches = new List<Type>(MaxTypeRows);
            var totalCount = 0;
            var generatedCount = 0;
            var listGenerated = normalizedType.Contains('<');
            ScanIndex();
            // a few generated types are worth their rows, and so are all of them if nothing else matched
            if (generatedCount > 0 && (generatedCount <= MaxListedNoiseRows || totalCount == 0))
            {
                listGenerated = true;
                generatedCount = 0;
                ScanIndex();
            }

            void ScanIndex()
            {
                matches.Clear();
                totalCount = 0;
                var workerCount = GetParallelScanWorkerCount(index.Count);
                if (workerCount == 1)
                {
                    Scan(0, index.Count, matches, ref totalCount, ref generatedCount);
                    return;
                }

                // each worker owns a contiguous range so merging preserves the sorted index order.
                var workerMatches = new List<Type>[workerCount];
                var workerCounts = new (int Total, int Generated)[workerCount];
                Parallel.For(0, workerCount, workerIndex =>
                {
                    var localMatches = new List<Type>(MaxTypeRows);
                    var localCount = 0;
                    var localGenerated = 0;
                    var start = (int)((long)index.Count * workerIndex / workerCount);
                    var end = (int)((long)index.Count * (workerIndex + 1) / workerCount);
                    Scan(start, end, localMatches, ref localCount, ref localGenerated);
                    workerMatches[workerIndex] = localMatches;
                    workerCounts[workerIndex] = (localCount, localGenerated);
                });

                for (var workerIndex = 0; workerIndex < workerCount; workerIndex++)
                {
                    totalCount += workerCounts[workerIndex].Total;
                    generatedCount += workerCounts[workerIndex].Generated;
                    var remaining = MaxTypeRows - matches.Count;
                    var localMatches = workerMatches[workerIndex];
                    var toCopy = Math.Min(remaining, localMatches.Count);
                    for (var matchIndex = 0; matchIndex < toCopy; matchIndex++)
                        matches.Add(localMatches[matchIndex]);
                }
            }

            void Scan(int start, int end, List<Type> destination, ref int count, ref int generated)
            {
                for (var indexPosition = start; indexPosition < end; indexPosition++)
                {
                    var type = index[indexPosition];
                    if (!MatchesTypeKind(index, indexPosition, mode.TypeKind))
                        continue;

                    if (normalizedType.Length > 0
                        && !MatchesTypeName(index, indexPosition, typeNameQuery))
                        continue;

                    if (normalizedMember.Text.Length > 0
                        && !(declaringTypes?.Contains(type)
                             ?? TypeDeclaresMatchingMember(type, mode.MemberKind, normalizedMember)))
                        continue;

                    if (!listGenerated && GetTypeSearchInfo(index, indexPosition).Name.StartsWith('<'))
                    {
                        generated++;
                        continue;
                    }

                    count++;
                    if (destination.Count < MaxTypeRows)
                        destination.Add(type);
                }
            }

            // filtering the sorted type index preserves its deterministic output order.
            using var pooledBuilder = BridgeStringBuilderPool.Rent(out var builder);
            AppendLoadWarning(builder, loadWarning);
            if (totalCount == 0)
            {
                builder.Append("No types matched.");
                return BridgeCommandResult.Success(builder.ToTrimmedString());
            }

            if (totalCount > MaxTypeRows)
                AppendHeader(builder, "Types", totalCount, MaxTypeRows);

            for (var matchIndex = 0; matchIndex < matches.Count; matchIndex++)
                AppendType(builder, matches[matchIndex]);

            AppendTruncation(builder, totalCount, MaxTypeRows, "types");
            if (generatedCount > 0)
            {
                builder.AppendLine();
                builder.AppendLine($"Hidden: {generatedCount} compiler-generated types. A `type` that contains `<` lists them.");
            }
            return BridgeCommandResult.Success(builder.ToTrimmedString());
        }

        static BridgeCommandResult SearchMembers(
            IReadOnlyList<Type> index,
            ReflectMode mode,
            string typeQuery,
            string memberQuery,
            string loadWarning
        )
        {
            var normalizedType = NormalizeQuery(typeQuery);
            var normalizedMember = new MemberQuery(memberQuery);
            if (normalizedType.Length == 0 && normalizedMember.Text.Length == 0)
                return BridgeCommandResult.Error(
                    "The member modes of `reflect` require `type` or `member`. Examples: "
                    + "`reflect(mode: \"members\", type: \"Camera\")` or `reflect(mode: \"methods\", member: \"Awake\")`."
                );

            if (normalizedType.Length > 0)
                return SearchSpecificTypeMembers(index, mode, normalizedType, normalizedMember, loadWarning);

            var matches = CollectWideMemberMatches(index, mode.MemberKind, normalizedMember);
            return ReportWideMembers(matches, normalizedMember, loadWarning);
        }

        static BridgeCommandResult SearchSpecificTypeMembers(
            IReadOnlyList<Type> index,
            ReflectMode mode,
            string typeQuery,
            MemberQuery memberQuery,
            string loadWarning
        )
        {
            var match = MatchSingleType(index, typeQuery);
            if (match.Kind == TypeMatchKind.None)
                return BridgeCommandResult.Error($"No type matched `{typeQuery}`.");

            if (match.Kind == TypeMatchKind.Ambiguous)
                return BridgeCommandResult.Ambiguous(TypeCandidates(
                    $"Multiple types match `{typeQuery}`. Rerun with a full type name or `Full.Type.Name, AssemblyName`.",
                    match.Candidates,
                    match.CandidateCount
                ));

            var target = match.Type!;
            using var pooledBuilder = BridgeStringBuilderPool.Rent(out var builder);
            AppendLoadWarning(builder, loadWarning);
            builder.AppendLine(
                $"Members for {ReflectionTypeFormatter.FormatType(target, includeNamespace: true)}"
            );
            builder.AppendLine($"Assembly: {GetAssemblyName(target.Assembly)}");
            AppendTypeHierarchy(builder, target);
            builder.AppendLine();

            var appendedAny = AppendTypeScopedMembers(builder, target, mode.MemberKind, memberQuery);

            if (!appendedAny)
                builder.Append("No members matched.");

            return BridgeCommandResult.Success(builder.ToTrimmedString());
        }

        static BridgeCommandResult ReportWideMembers(
            WideMemberCollector collector,
            MemberQuery memberQuery,
            string loadWarning
        )
        {
            var hiddenStubs = collector.HideNativeStubs(memberQuery);

            var matches = collector.GetSortedMatches();
            var members = new List<MemberDisplay>(matches.Count);
            foreach (var match in matches)
                members.Add(ReflectionMemberFormatter.FormatMemberMatch(match));

            using var pooledBuilder = BridgeStringBuilderPool.Rent(out var builder);
            AppendLoadWarning(builder, loadWarning);
            if (collector.TotalCount == 0)
            {
                builder.Append("No members matched.");
                return BridgeCommandResult.Success(builder.ToTrimmedString());
            }

            if (collector.TotalCount > MaxWideMemberRows)
                AppendHeader(builder, "Members", collector.TotalCount, MaxWideMemberRows);

            Type? currentType = null;
            ReflectMemberKind currentKind = ReflectMemberKind.None;
            var compatibilityDisplay = GetDetourCompatibilityDisplay(members);
            var shown = 0;
            foreach (var member in members)
            {
                if (currentType != member.DeclaringType)
                {
                    if (shown > 0)
                        builder.AppendLine();

                    currentType = member.DeclaringType;
                    currentKind = ReflectMemberKind.None;
                    builder.Append("Containing Type: ");
                    builder.Append(
                        ReflectionTypeFormatter.FormatType(
                            currentType,
                            includeNamespace: true
                        )
                    );
                    builder.Append(" (");
                    builder.Append(GetAssemblyName(currentType.Assembly));
                    builder.AppendLine(")");
                }

                if (currentKind != member.Kind)
                {
                    currentKind = member.Kind;
                    AppendMemberKindHeader(builder, currentKind, ref compatibilityDisplay);
                }

                AppendMember(builder, member, compatibilityDisplay);
                shown++;
            }

            AppendTruncation(builder, collector.TotalCount, MaxWideMemberRows, "members");
            AppendHiddenNativeStubs(builder, hiddenStubs);
            return BridgeCommandResult.Success(builder.ToTrimmedString());
        }

    }
}
