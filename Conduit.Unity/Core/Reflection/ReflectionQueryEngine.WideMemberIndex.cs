#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;

namespace Conduit
{
    static partial class ReflectionQueryEngine
    {
        static IEnumerable<(ReflectMemberKind Kind, bool AccessorsOnly)> WideIndexKeys(
            ReflectMemberKind kind, MemberQuery query)
        {
            if (kind is ReflectMemberKind.None or ReflectMemberKind.Field)
                yield return (ReflectMemberKind.Field, false);
            if (kind is ReflectMemberKind.None or ReflectMemberKind.Property)
                yield return (ReflectMemberKind.Property, false);
            if (kind is ReflectMemberKind.None or ReflectMemberKind.Method)
            {
                yield return (ReflectMemberKind.Method, false);
                if (query.IncludesAccessors)
                    yield return (ReflectMemberKind.Method, true);
            }
            if (kind is ReflectMemberKind.None or ReflectMemberKind.Constructor)
                yield return (ReflectMemberKind.Constructor, false);
        }

        static bool HasWideMemberIndexes(ReflectMemberKind kind, MemberQuery query)
        {
            lock (IndexLock)
                foreach (var key in WideIndexKeys(kind, query))
                    if (!wideIndexes.ContainsKey(key))
                        return false;
            return true;
        }

        static WideMemberIndex GetWideMemberIndex(
            IReadOnlyList<Type> types,
            ReflectMemberKind kind,
            bool accessorsOnly)
        {
            var key = (kind, accessorsOnly);
            lock (IndexLock)
                if (wideIndexes.TryGetValue(key, out var cached))
                    return cached;

            // Share cold builds without blocking assembly loads or unrelated queries on IndexLock.
            lock (WideBuildLock)
            {
                while (true)
                {
                    lock (IndexLock)
                    {
                        if (wideIndexes.TryGetValue(key, out var cached))
                            return cached;
                        types = cachedIndex ?? types;
                    }

                    var built = new WideMemberIndex(BuildWideMemberIndex(types, kind, accessorsOnly));
                    lock (IndexLock)
                    {
                        if (!ReferenceEquals(types, cachedIndex))
                            continue;

                        wideIndexes.Add(key, built);
                        return built;
                    }
                }
            }
        }

        static WideMemberIndexSegment[] BuildWideMemberIndex(
            IReadOnlyList<Type> types,
            ReflectMemberKind kind,
            bool accessorsOnly = false)
        {
            var segments = new List<WideMemberIndexSegment>();
            var members = new List<WideMemberIndexEntry>();
            string? currentAssemblyName = null;
            for (var position = 0; position < types.Count; position++)
            {
                var type = types[position];
                var info = GetTypeSearchInfo(types, position);
                if (currentAssemblyName != info.AssemblyName)
                {
                    FlushSegment();
                    currentAssemblyName = info.AssemblyName;
                }

                var groupStart = members.Count;
                // the global index retains each member; avoid also retaining one cached array per loaded type.
                switch (kind)
                {
                    case ReflectMemberKind.Field:
                        AddWideMembers(
                            members,
                            type,
                            fieldCache.TryGetValue(type, out var fields)
                                ? fields
                                : type.GetFields(DeclaredMembers)
                        );
                        break;
                    case ReflectMemberKind.Property:
                        AddWideMembers(
                            members,
                            type,
                            propertyCache.TryGetValue(type, out var properties)
                                ? properties
                                : type.GetProperties(DeclaredMembers)
                        );
                        break;
                    case ReflectMemberKind.Method:
                        AddWideMethods(
                            members,
                            type,
                            methodCache.TryGetValue(type, out var methods)
                                ? methods
                                : type.GetMethods(DeclaredMembers),
                            accessorsOnly
                        );
                        break;
                    case ReflectMemberKind.Constructor:
                        AddWideMembers(
                            members,
                            type,
                            constructorCache.TryGetValue(type, out var constructors)
                                ? constructors
                                : type.GetConstructors(DeclaredMembers)
                        );
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(kind));
                }

                if (members.Count == groupStart)
                    continue;

                // Cached searches rank types and match constructors by short name on the main thread.
                info = typeSearchInfoCache.GetOrAdd(type, info);
                if (kind == ReflectMemberKind.Constructor && (info.IsGenericType || info.IsNested))
                    info.ShortDisplayName(type);

                members.Sort(
                    groupStart,
                    members.Count - groupStart,
                    WideMemberIndexEntry.WithinTypeComparer
                );
            }

            FlushSegment();
            return segments.ToArray();

            void FlushSegment()
            {
                if (members.Count == 0 || currentAssemblyName == null)
                    return;

                segments.Add(new(currentAssemblyName, members.ToArray()));
                members.Clear();
            }
        }

        static void AddWideMembers(
            List<WideMemberIndexEntry> members,
            Type declaringType,
            MemberInfo[] values)
        {
            foreach (var value in values)
                members.Add(new(declaringType, value));
        }

        static void AddWideMethods(
            List<WideMemberIndexEntry> members,
            Type declaringType,
            MethodInfo[] values,
            bool accessorsOnly)
        {
            foreach (var value in values)
                if (ReflectionMemberFormatter.IsPropertyOrEventAccessor(value) == accessorsOnly)
                    members.Add(new(declaringType, value));
        }

        static void ExtendWideMemberIndexes(
            IReadOnlyList<Type> addedTypes,
            IReadOnlyList<Type> expectedTypeIndex)
        {
            foreach (var (key, index) in wideIndexes)
            {
                var segments = BuildWideMemberIndex(addedTypes, key.Kind, key.AccessorsOnly);
                // Metadata inspection can load another assembly reentrantly.
                if (!ReferenceEquals(expectedTypeIndex, cachedIndex))
                {
                    wideIndexes.Clear();
                    return;
                }

                if (segments.Length > 0)
                    index.AddSegments(segments);
            }
        }

        internal static int CompareWideMemberEntries(
            WideMemberIndexEntry left,
            WideMemberIndexEntry right)
        {
            var type = CompareTypes(left.DeclaringType, right.DeclaringType);
            if (type != 0)
                return type;

            var name = string.Compare(left.Name, right.Name, StringComparison.Ordinal);
            return name != 0
                ? name
                : WideMemberIndexEntry.GetMetadataToken(left.Member)
                    .CompareTo(WideMemberIndexEntry.GetMetadataToken(right.Member));
        }

        sealed class WideMemberCollector
        {
            readonly List<MemberMatch> matches = new(MaxWideMemberRows);
            WideMemberCollector? nativeStubs;

            internal int TotalCount { get; private set; }

            internal void Add(MemberMatch match)
            {
                var destination = ReflectionMemberFormatter.IsNativeStub(match.Member) ? nativeStubs ??= new() : this;
                destination.TotalCount++;
                destination.AddCandidate(match);
            }

            internal void MergeInto(WideMemberCollector destination)
            {
                destination.TotalCount += TotalCount;
                foreach (var match in matches)
                    destination.AddCandidate(match);
                nativeStubs?.MergeInto(destination.nativeStubs ??= new());
            }

            /// <summary>Lists the native stubs if the search is for them or found little else.</summary>
            /// <returns>How many stay out of the result.</returns>
            internal int HideNativeStubs(MemberQuery query)
            {
                if (nativeStubs is not { } stubs)
                    return 0;

                nativeStubs = null;
                if (stubs.TotalCount > MaxListedNoiseRows && TotalCount > 0 && !ListsNativeStubs(query))
                    return stubs.TotalCount;

                stubs.MergeInto(this);
                return 0;
            }

            void AddCandidate(MemberMatch match)
            {
                if (matches.Count < MaxWideMemberRows)
                {
                    matches.Add(match);
                    if (matches.Count == MaxWideMemberRows)
                        BuildHeap();
                    return;
                }

                // Only the first MaxWideMemberRows form the heap. Overloads tied at the
                // cutoff follow it so discarded groups never need their signatures read.
                var cutoff = matches[0];
                var rank = ReflectionMemberFormatter.CompareMemberMatches(match, cutoff);
                if (rank > 0)
                    return;
                if (rank == 0)
                {
                    matches.Add(match);
                    return;
                }

                matches[0] = match;
                SiftDown(0);
                if (ReflectionMemberFormatter.CompareMemberMatches(cutoff, matches[0]) == 0)
                    matches.Add(cutoff);
                else
                    TrimTies();
            }

            internal List<MemberMatch> GetSortedMatches()
            {
                matches.Sort(ReflectionMemberFormatter.CompareMemberMatchesWithSignatures);
                TrimTies();
                return matches;
            }

            void TrimTies()
            {
                if (matches.Count > MaxWideMemberRows)
                    matches.RemoveRange(MaxWideMemberRows, matches.Count - MaxWideMemberRows);
            }

            void BuildHeap()
            {
                for (var index = MaxWideMemberRows / 2 - 1; index >= 0; index--)
                    SiftDown(index);
            }

            void SiftDown(int index)
            {
                while (true)
                {
                    var left = index * 2 + 1;
                    if (left >= MaxWideMemberRows)
                        return;

                    var right = left + 1;
                    var worse = right < MaxWideMemberRows
                                && ReflectionMemberFormatter.CompareMemberMatches(matches[right], matches[left]) > 0
                        ? right
                        : left;
                    if (ReflectionMemberFormatter.CompareMemberMatches(matches[worse], matches[index]) <= 0)
                        return;

                    (matches[index], matches[worse]) = (matches[worse], matches[index]);
                    index = worse;
                }
            }
        }

    }
}
