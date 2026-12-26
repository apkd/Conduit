#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
#if UNITY_7000_0_OR_NEWER
using UnityEngine.Assemblies;
#endif

namespace Conduit
{
    /// <summary>Accesses the assemblies of the current script load, including code compiled by the server.</summary>
    static class ScriptAssemblies
    {
#if UNITY_7000_0_OR_NEWER
        internal static IReadOnlyList<Assembly> Loaded => CurrentAssemblies.GetLoadedAssemblies();

        internal static string? PathOf(Assembly assembly) => UnityEngine.AssemblyExtension.GetLoadedAssemblyPath(assembly);

        internal static Assembly Load(byte[] image, byte[]? symbols) => CurrentAssemblies.LoadFromBytes(image, symbols);
#else
        internal static IReadOnlyList<Assembly> Loaded => AppDomain.CurrentDomain.GetAssemblies();

        internal static string PathOf(Assembly assembly) => assembly.Location;

        internal static Assembly Load(byte[] image, byte[]? symbols)
        {
            if (symbols == null)
                return Assembly.Load(image);

            try
            {
                return Assembly.Load(image, symbols);
            }
            catch (ArgumentException)
            {
                // some Unity Mono versions reject portable PDBs while accepting the same PE image.
                return Assembly.Load(image);
            }
        }
#endif

        internal static bool IsGenerated(string? name)
            => name != null && (name.StartsWith("ConduitSnippet_", StringComparison.Ordinal)
                             || name.StartsWith("ConduitDetour_", StringComparison.Ordinal));
    }
}
