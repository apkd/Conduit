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
    static partial class ReflectionQueryEngine
    {
        static IReadOnlyList<Type> LoadIndex(out string warning)
        {
            lock (IndexLock)
            {
                if (cachedIndex == null)
                {
                    if (indexBuild is { IsCompletedSuccessfully: true, Result: var (index, exactTypes, assemblies, buildWarning) })
                    {
                        var laterWarning = cachedLoadWarning;
                        cachedIndex = index;
                        exactTypeLookup = exactTypes;
                        cachedLoadWarning = buildWarning;
                        if (laterWarning.Length > 0)
                            AppendLoadWarning(laterWarning);
                        pendingLoadedTypes?.RemoveAll(type => assemblies.Contains(type.Assembly));
                    }
                    else
                    {
                        cachedIndex = BuildIndex(out cachedLoadWarning);
                        // collected for an unfinished worker, and now part of this index
                        pendingLoadedTypes = null;
                    }

                    indexBuild = null;
                }

                AddDynamicTypes();
                // generated snippets are folded into the sorted index only when reflection needs them.
                ApplyPendingLoadedTypes();
                warning = cachedLoadWarning;
                return cachedIndex;
            }
        }

        /// <summary>Builds the index on a worker. The first one after a script reload takes over a second.</summary>
        internal static Task PrepareIndexAsync()
        {
            lock (IndexLock)
            {
                if (cachedIndex != null)
                    return Task.CompletedTask;
                if (indexBuild != null)
                    return indexBuild;

                // Unity 7 lists the loaded assemblies on the main thread only. later ones arrive through AddLoadedAssembly.
                var loaded = new List<Assembly>(ScriptAssemblies.Loaded);
                return indexBuild = Task.Run(() =>
                {
                    try
                    {
                        return BuildIndex(loaded);
                    }
                    catch (Exception)
                    {
                        // the main thread builds the index instead and reports the error
                        return ((TypeIndex, Dictionary<string, Type?>, HashSet<Assembly>, string)?)null;
                    }
                });
            }
        }

        // a dynamic assembly is empty when it is loaded, and gets its types one by one
        static void AddDynamicTypes()
        {
            var types = new List<Type>();
            using var pooledWarnings = BridgeStringBuilderPool.Rent(out var unfinished);
            foreach (var assembly in ScriptAssemblies.Loaded)
                if (assembly.IsDynamic)
                    AppendAssemblyTypes(types, assembly, unfinished);

            types.RemoveAll(static type => !dynamicTypes.Add(type));
            if (types.Count > 0)
                (pendingLoadedTypes ??= new()).AddRange(types);
        }

        internal static IReadOnlyList<Type> LoadIndexForHelpers()
            => LoadIndex(out _);

        internal static int GetParallelScanWorkerCount(int entryCount)
            => Math.Min(
                Math.Min(Environment.ProcessorCount, MaxParallelScanWorkers),
                Math.Max(1, entryCount / ParallelScanEntriesPerWorker)
            );

        internal static TypeIndex BuildIndex(out string warning)
        {
            var types = new List<Type>();
            using var pooledWarnings = BridgeStringBuilderPool.Rent(out var warnings);
            var assemblies = new HashSet<Assembly>();
            // GetTypes can load dependencies reentrantly; include them before publishing the index.
            while (AppendNewAssemblies(types, assemblies, ScriptAssemblies.Loaded, warnings)) { }

            warning = warnings.ToTrimmedString();
            return SortIndex(types);
        }

        internal static (TypeIndex Index, Dictionary<string, Type?> ExactTypes, HashSet<Assembly> Assemblies, string Warning)? BuildIndex(
            IReadOnlyList<Assembly> loaded)
        {
            var types = new List<Type>();
            var assemblies = new HashSet<Assembly>();
            using var pooledWarnings = BridgeStringBuilderPool.Rent(out var warnings);
            AppendNewAssemblies(types, assemblies, loaded, warnings);
            var index = SortIndex(types);
            return (index, BuildExactTypeLookup(index), assemblies, warnings.ToTrimmedString());
        }

        static bool AppendNewAssemblies(List<Type> types, HashSet<Assembly> known, IReadOnlyList<Assembly> loaded, StringBuilder warnings)
        {
            var added = false;
            foreach (var assembly in loaded)
            {
                if (assembly.IsDynamic || !known.Add(assembly))
                    continue;

                added = true;
                AppendAssemblyTypes(types, assembly, warnings);
            }

            return added;
        }

        static void AppendAssemblyTypes(List<Type> types, Assembly assembly, StringBuilder warnings)
        {
            // snippets and detours stay loaded until the next domain reload and would flood every later search.
            if (ScriptAssemblies.IsGenerated(GetAssemblyName(assembly)))
                return;

            try
            {
                types.AddRange(assembly.GetTypes());
            }
            catch (ReflectionTypeLoadException exception)
            {
                foreach (var type in exception.Types)
                    if (type != null)
                        types.Add(type);

                AppendLoadFailure(exception);
            }
            catch (Exception exception)
            {
                AppendLoadFailure(exception);
            }

            void AppendLoadFailure(Exception exception)
            {
                if (warnings.Length == 0)
                    warnings.AppendLine("Warning: some loaded assemblies could not be fully reflected.");
                else if (warnings[^1] != '\n')
                    warnings.AppendLine();

                warnings.Append("- ")
                    .Append(assembly.GetName().Name)
                    .Append(": ")
                    .AppendLine(exception.Message);
            }
        }

        static void SortTypes(List<Type> types) => types.Sort(CompareTypes);

        static TypeIndex SortIndex(List<Type> types)
        {
            var entries = new List<TypeSortEntry>(types.Count);
            foreach (var type in types)
            {
                var info = CreateTypeSearchInfo(type);
                if (!IsPerAssemblyCopy(info))
                    entries.Add(new(type, info));
            }

            // precomputed keys avoid repeated Mono reflection and cache lookups in the O(n log n) sort.
            entries.Sort(static (left, right) =>
            {
                var assembly = string.Compare(
                    left.SearchInfo.AssemblyName,
                    right.SearchInfo.AssemblyName,
                    StringComparison.Ordinal
                );
                return assembly != 0
                    ? assembly
                    : string.Compare(
                        left.SearchInfo.FullName,
                        right.SearchInfo.FullName,
                        StringComparison.Ordinal
                    );
            });

            var sortedTypes = new Type[entries.Count];
            var searchInfos = new TypeSearchInfo[entries.Count];
            for (var index = 0; index < entries.Count; index++)
            {
                sortedTypes[index] = entries[index].Type;
                searchInfos[index] = entries[index].SearchInfo;
            }

            return new(sortedTypes, searchInfos);
        }

        // compilers emit these into every assembly, so hundreds of copies would bury the types people search for.
        static bool IsPerAssemblyCopy(TypeSearchInfo info)
            => info.FullName.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal)
               || info.FullName.StartsWith("UnitySourceGeneratedAssemblyMonoScriptTypes_v1", StringComparison.Ordinal)
               || info.FullName == "Microsoft.CodeAnalysis.EmbeddedAttribute";

        static TypeIndex MergeTypes(TypeIndex existing, IReadOnlyList<Type> added)
        {
            var mergedTypes = new Type[existing.Count + added.Count];
            var mergedSearchInfos = new TypeSearchInfo[mergedTypes.Length];
            var addedSearchInfos = new TypeSearchInfo[added.Count];
            for (var index = 0; index < added.Count; index++)
                addedSearchInfos[index] = GetTypeSearchInfo(added[index]);

            var existingIndex = 0;
            var addedIndex = 0;
            var mergedIndex = 0;
            while (existingIndex < existing.Count && addedIndex < added.Count)
            {
                if (CompareTypeSearchInfo(
                        existing.SearchInfos[existingIndex],
                        addedSearchInfos[addedIndex]
                    ) <= 0)
                    Add(existing[existingIndex], existing.SearchInfos[existingIndex++]);
                else
                    Add(added[addedIndex], addedSearchInfos[addedIndex++]);
            }

            while (existingIndex < existing.Count)
                Add(existing[existingIndex], existing.SearchInfos[existingIndex++]);
            while (addedIndex < added.Count)
                Add(added[addedIndex], addedSearchInfos[addedIndex++]);
            return new(mergedTypes, mergedSearchInfos);

            void Add(Type type, TypeSearchInfo searchInfo)
            {
                mergedTypes[mergedIndex] = type;
                mergedSearchInfos[mergedIndex++] = searchInfo;
            }
        }

        internal static int CompareTypes(Type? left, Type? right)
        {
            var leftInfo = left == null ? null : GetTypeSearchInfo(left);
            var rightInfo = right == null ? null : GetTypeSearchInfo(right);
            return CompareTypeSearchInfo(leftInfo, rightInfo);
        }

        static int CompareTypeSearchInfo(TypeSearchInfo? left, TypeSearchInfo? right)
        {
            var assembly = string.Compare(
                left?.AssemblyName,
                right?.AssemblyName,
                StringComparison.Ordinal
            );
            if (assembly != 0)
                return assembly;

            return string.Compare(
                left?.FullName,
                right?.FullName,
                StringComparison.Ordinal
            );
        }

        static string GetAssemblyName(Assembly? assembly)
            => assembly == null
                ? string.Empty
                : assemblyNameCache.GetOrAdd(assembly, static value => value.GetName().Name ?? string.Empty);

        static TypeSearchInfo GetTypeSearchInfo(Type type)
            => typeSearchInfoCache.GetOrAdd(type, static value => CreateTypeSearchInfo(value));

        static TypeSearchInfo CreateTypeSearchInfo(Type type)
        {
            var name = type.Name;
            return new(
                name,
                type.FullName ?? name,
                GetAssemblyName(type.Assembly),
                type.IsGenericType,
                type.IsNested,
                ClassifyType(type)
            );
        }

        static ReflectTypeKind ClassifyType(Type type)
        {
            if (type.IsInterface)
                return ReflectTypeKind.Interface;

            var baseType = type.BaseType;
            if (baseType == typeof(Enum))
                return ReflectTypeKind.Enum;
            if (baseType == typeof(MulticastDelegate))
                return ReflectTypeKind.Delegate;
            if (baseType == typeof(ValueType)
                && type != typeof(Enum))
                return ReflectTypeKind.Struct;
            return type == typeof(Delegate) || type == typeof(MulticastDelegate)
                ? ReflectTypeKind.Any
                : ReflectTypeKind.Class;
        }

        internal static string GetShortTypeName(Type type)
        {
            var info = GetTypeSearchInfo(type);
            if (!info.IsGenericType && !info.IsNested)
                return info.Name;

            return info.ShortDisplayName(type);
        }

        static string ShortTypeName(Type type) => GetShortTypeName(type);

        readonly struct TypeSortEntry
        {
            internal TypeSortEntry(Type type, TypeSearchInfo searchInfo)
            {
                Type = type;
                SearchInfo = searchInfo;
            }

            internal Type Type { get; }
            internal TypeSearchInfo SearchInfo { get; }
        }
    }
}
