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
        const int ParallelScanEntriesPerWorker = 2048;
        const int MaxParallelScanWorkers = 16;
        const BindingFlags DeclaredMembers = BindingFlags.Public
            | BindingFlags.NonPublic
            | BindingFlags.Instance
            | BindingFlags.Static
            | BindingFlags.DeclaredOnly;
        static readonly object IndexLock = new();
        static readonly ConcurrentDictionary<Type, FieldInfo[]> fieldCache = new();
        static readonly ConcurrentDictionary<Type, PropertyInfo[]> propertyCache = new();
        static readonly ConcurrentDictionary<Type, MethodInfo[]> methodCache = new();
        static readonly ConcurrentDictionary<Type, MethodInfo[]> methodWithoutAccessorsCache = new();
        static readonly ConcurrentDictionary<Type, ConstructorInfo[]> constructorCache = new();
        static readonly ConcurrentDictionary<Assembly, string> assemblyNameCache = new();
        static readonly ConcurrentDictionary<Type, TypeSearchInfo> typeSearchInfoCache = new();

        static TypeIndex? cachedIndex;
        static Task<(TypeIndex Index, Dictionary<string, Type?> ExactTypes, HashSet<Assembly> Assemblies, string Warning)?>? indexBuild;
        static List<Type>? pendingLoadedTypes;
        static readonly HashSet<Type> dynamicTypes = new();
        static Dictionary<string, Type?>? exactTypeLookup;
        static readonly Dictionary<(ReflectMemberKind Kind, bool AccessorsOnly), WideMemberIndex> wideIndexes = new();
        static readonly object WideBuildLock = new();
        static string cachedLoadWarning = string.Empty;

        static ReflectionQueryEngine()
            => AssemblyLoads.Subscribe(AddLoadedAssembly);

        static void AddLoadedAssembly(Assembly assembly)
        {
            if (assembly.IsDynamic)
                return;
            lock (IndexLock)
                if (cachedIndex == null && indexBuild == null)
                    return;

            var addedTypes = new List<Type>();
            using var pooledWarnings = BridgeStringBuilderPool.Rent(out var addedWarnings);
            AppendAssemblyTypes(addedTypes, assembly, addedWarnings);

            lock (IndexLock)
            {
                if (cachedIndex == null && indexBuild == null)
                    return;

                if (addedTypes.Count > 0)
                    (pendingLoadedTypes ??= new()).AddRange(addedTypes);

                if (addedWarnings.ToTrimmedString() is { Length: > 0 } warning)
                    AppendLoadWarning(warning);
            }
        }

        static void ApplyPendingLoadedTypes()
        {
            while (pendingLoadedTypes is { Count: > 0 } addedTypes)
            {
                pendingLoadedTypes = null;
                addedTypes.RemoveAll(static type => IsPerAssemblyCopy(GetTypeSearchInfo(type)));
                SortTypes(addedTypes);
                cachedIndex = MergeTypes(cachedIndex!, addedTypes);
                if (exactTypeLookup != null)
                    AddExactTypes(exactTypeLookup, addedTypes, loadedLater: true);
                ExtendWideMemberIndexes(addedTypes, cachedIndex);
            }
        }

        static void AppendLoadWarning(string warning)
        {
            var detailOffset = warning.IndexOf('\n');
            var detail = cachedLoadWarning.Length > 0 && detailOffset >= 0
                ? warning[(detailOffset + 1)..]
                : warning;
            cachedLoadWarning = cachedLoadWarning.Length == 0
                ? detail
                : cachedLoadWarning + "\n" + detail;
        }

    }
}
