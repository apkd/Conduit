#if ENABLE_CORECLR
#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace Conduit
{
    /// <summary>Allows generated code to access private members in other assemblies.</summary>
    /// <remarks>.NET skips its access checks for the assemblies that the calling assembly names in this attribute.
    /// The server already adds the attributes to the replacements that it compiles.</remarks>
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    static class PrivateAccess
    {
        static readonly ConstructorInfo constructor = typeof(IgnoresAccessChecksToAttribute).GetConstructors()[0];

        internal static void Enable(Assembly assembly, Assembly target)
        {
            if (assembly is not AssemblyBuilder builder)
                return;

            // code of the target can also use internal members of assemblies that it references
            foreach (var name in target.GetReferencedAssemblies().Append(target.GetName()))
                builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, new object[] { name.Name! }));
        }
    }
}

namespace System.Runtime.CompilerServices
{
    // .NET finds the attribute by its name. it has no public definition.
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    sealed class IgnoresAccessChecksToAttribute : Attribute
    {
        public IgnoresAccessChecksToAttribute(string assemblyName) => AssemblyName = assemblyName;

        public string AssemblyName { get; }
    }
}
#endif
