#if ENABLE_CORECLR
#nullable enable

using System;
using System.Linq;

namespace Conduit
{
    /// <summary>Answers questions about function-pointer types, which reflection describes completely on .NET.</summary>
    static class FunctionPointers
    {
        internal static bool IsFunctionPointer(Type type) => type.IsFunctionPointer;

        /// <summary>Also compares calling conventions and modifiers, which only the types from <see cref="SignatureType"/> have.</summary>
        internal static bool Match(Type left, Type right)
        {
            return left.UnderlyingSystemType == right.UnderlyingSystemType && Describe(left) == Describe(right);

            // the names of other types are not needed, because these are the same
            static string Describe(Type type)
                => type.HasElementType ? Describe(type.GetElementType()!)
                    : type.IsFunctionPointer ? Format(type, Describe)
                    : string.Concat(type.GenericTypeArguments.Select(Describe));
        }

        // reflection cannot load types with signatures that C# does not know
        internal static string? GetUnsupportedReason(Type type) => null;

        /// <summary>Formats the C# declaration. Only types that reflection calls "modified" show the calling conventions.</summary>
        internal static string Format(Type type, Func<Type, string> formatType)
        {
            const string conventionPrefix = "CallConv";
            var conventions = type.GetFunctionPointerCallingConventions()
                .Select(static convention => convention.Name.Substring(conventionPrefix.Length))
                .Reverse() // the last one in the metadata is the first one in C#
                .ToArray();
            var parts = type.GetFunctionPointerParameterTypes()
                .Select(part => FormatPart(part, "in "))
                .Append(FormatPart(type.GetFunctionPointerReturnType(), "ref readonly "));
            return "delegate*"
                   + (type.IsUnmanagedFunctionPointer ? " unmanaged" : "")
                   + (conventions.Length > 0 ? $"[{string.Join(", ", conventions)}]" : "")
                   + $"<{string.Join(", ", parts)}>";

            string FormatPart(Type part, string readOnlyPrefix)
            {
                var modifiers = part.GetRequiredCustomModifiers()
                    .Concat(part.GetOptionalCustomModifiers())
                    .Select(static modifier => modifier.Name)
                    .ToArray();
                var prefix = !part.IsByRef ? ""
                    : modifiers.Contains("InAttribute") ? readOnlyPrefix
                    : modifiers.Contains("OutAttribute") ? "out "
                    : modifiers.Contains("RequiresLocationAttribute") ? "ref readonly "
                    : "ref ";
                return prefix + formatType(part);
            }
        }
    }
}
#endif
