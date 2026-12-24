#nullable enable

using System;

namespace Conduit
{
    readonly struct BurstTarget
    {
        internal readonly string DisplayName;
        internal readonly string MethodName;
        internal readonly string DeclaringTypeName;
        internal readonly string JobTypeName;
        internal readonly string AssemblyName;
        internal readonly Func<string>? GetOptions;
        internal readonly Func<string, string>? GetDisassembly;
        internal readonly bool CanCombineDumps;

        internal BurstTarget(
            string displayName,
            string methodName,
            string declaringTypeName,
            string jobTypeName,
            string? assemblyName = null,
            Func<string>? getOptions = null,
            Func<string, string>? getDisassembly = null,
            bool canCombineDumps = false
        )
        {
            DisplayName = displayName ?? string.Empty;
            MethodName = methodName ?? string.Empty;
            DeclaringTypeName = declaringTypeName ?? string.Empty;
            JobTypeName = jobTypeName ?? string.Empty;
            AssemblyName = assemblyName ?? string.Empty;
            GetOptions = getOptions;
            GetDisassembly = getDisassembly;
            CanCombineDumps = canCombineDumps;
        }
    }
}
