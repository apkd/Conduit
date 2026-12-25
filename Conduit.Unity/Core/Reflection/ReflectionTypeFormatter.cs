#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;

namespace Conduit
{
    enum TypeNameFormat { Short, Qualified }

    static class ReflectionTypeFormatter
    {
        internal static string FormatType(Type type, bool includeNamespace = false)
        {
            if (type.IsByRef)
                type = type.GetElementType() ?? type;

            if (FunctionPointers.IsFunctionPointer(type))
                return FunctionPointers.Format(type, part => FormatType(part, includeNamespace));

            if (type.IsPointer)
                return FormatType(type.GetElementType() ?? typeof(void), includeNamespace) + "*";

            if (type.IsArray)
                return FormatType(type.GetElementType() ?? typeof(object), includeNamespace) + "[" + new string(',', type.GetArrayRank() - 1) + "]";

            var unmodified = type.UnderlyingSystemType; // the parts of a function pointer can have custom modifiers
            if (ReflectionTypeAliases.TryGetName(unmodified, out var alias))
                return alias;

            if (Nullable.GetUnderlyingType(unmodified) != null)
                return FormatType(type.GetGenericArguments()[0], includeNamespace) + "?";

            if (unmodified.IsGenericParameter)
                return unmodified.Name;

            return DisplayTypeName(type, includeNamespace);
        }

        internal static string DisplayTypeName(Type type, bool includeNamespace)
        {
            var arguments = type.IsGenericType ? type.GetGenericArguments() : Type.EmptyTypes;
            type = type.UnderlyingSystemType;
            if (!includeNamespace && !type.IsNested && !type.IsGenericType)
                return CSharpIdentifier.Escape(type.Name);

            var hierarchy = new Stack<Type>();
            for (var current = type; current != null; current = current.DeclaringType)
                hierarchy.Push(current);

            var argumentIndex = 0;
            using var pooledBuilder = BridgeStringBuilderPool.Rent(out var builder);
            while (hierarchy.Count > 0)
            {
                var part = hierarchy.Pop();
                if (builder.Length == 0 && includeNamespace && !string.IsNullOrEmpty(part.Namespace))
                    builder.Append(CSharpIdentifier.EscapeQualified(part.Namespace)).Append('.');
                else if (builder.Length > 0)
                    builder.Append('.');

                builder.Append(CSharpIdentifier.Escape(GetTypeName(part, out var arity)));
                if (arity == 0)
                    continue;

                builder.Append('<');
                for (var index = 0; index < arity; index++)
                {
                    if (index > 0)
                        builder.Append(", ");

                    builder.Append(argumentIndex < arguments.Length
                        ? FormatType(arguments[argumentIndex++], includeNamespace)
                        : "?");
                }

                builder.Append('>');
            }

            return builder.ToString();
        }

        internal static string GetTypeName(Type type, out int arity)
        {
            // obfuscated metadata can contain backticks unrelated to generic parameters.
            arity = type.GetGenericArguments().Length - (type.DeclaringType?.GetGenericArguments().Length ?? 0);
            var name = type.Name;
            if (arity == 0)
                return name;
            var suffix = "`" + arity.ToString(CultureInfo.InvariantCulture);
            return name.EndsWith(suffix, StringComparison.Ordinal)
                ? name.Substring(0, name.Length - suffix.Length)
                : name;
        }

        internal static string JoinTypes(Type[] types, int max)
        {
            using var pooledBuilder = BridgeStringBuilderPool.Rent(out var builder);
            var shown = Math.Min(types.Length, max);
            for (var index = 0; index < shown; index++)
            {
                if (index > 0)
                    builder.Append(", ");

                builder.Append(FormatType(types[index], includeNamespace: true));
            }

            if (types.Length > shown)
            {
                builder.Append(", +");
                builder.AppendInvariant(types.Length - shown);
                builder.Append(" more");
            }

            return builder.ToString();
        }

        internal static string TypeKindLabel(Type type)
        {
            if (type.IsEnum)
                return "enum";
            if (type.IsInterface)
                return "interface";
            if (type.IsSubclassOf(typeof(MulticastDelegate)))
                return "delegate";
            if (type.IsValueType)
            {
                var readOnly = HasTypeAttribute(
                    type,
                    "System.Runtime.CompilerServices.IsReadOnlyAttribute"
                );
                if (type.IsByRefLike)
                    return readOnly ? "readonly ref struct" : "ref struct";
                return readOnly ? "readonly struct" : "struct";
            }
            return "class";
        }

        static bool HasTypeAttribute(Type type, string fullName)
        {
            foreach (var attribute in type.GetCustomAttributesData())
                if (attribute.AttributeType.FullName == fullName)
                    return true;

            return false;
        }

    }
}
