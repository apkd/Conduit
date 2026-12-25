#nullable enable

using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;

namespace Conduit
{
    /// <summary>Removes the player bridge from builds that are not development builds.</summary>
    /// <remarks>Its assembly requires DEBUG, but Unity 7 also defines that in other builds if their Managed Code Variant is Debug.</remarks>
    sealed class RuntimeBridgeBuildFilter : IFilterBuildAssemblies
    {
        public int callbackOrder => 0;

        public string[] OnFilterAssemblies(BuildOptions buildOptions, string[] assemblies)
            => (buildOptions & BuildOptions.Development) != 0
                ? assemblies
                : Array.FindAll(assemblies, static path => Path.GetFileName(path) != "Conduit.Unity.Runtime.dll");
    }
}
