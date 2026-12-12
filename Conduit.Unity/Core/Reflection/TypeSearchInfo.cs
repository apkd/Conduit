#nullable enable

using System;

namespace Conduit
{
    sealed class TypeSearchInfo
    {
        internal readonly string Name;
        internal readonly string FullName;
        internal readonly string AssemblyName;
        internal readonly bool IsGenericType;
        internal readonly bool IsNested;
        internal readonly ReflectTypeKind Kind;
        string? shortDisplayName;
        string? fullDisplayName;
        bool simpleGenericParameters;

        internal string ShortDisplayName(Type type)
            => shortDisplayName ??= ReflectionTypeFormatter.DisplayTypeName(type, includeNamespace: false);

        internal string FullDisplayName(Type type)
            => fullDisplayName ??= ReflectionTypeFormatter.DisplayTypeName(type, includeNamespace: true);

        internal bool CanIntroduceDots(Type type)
        {
            if (simpleGenericParameters)
                return false;
            if (!type.IsGenericTypeDefinition
                || Array.Exists(type.GetGenericArguments(), static parameter => parameter.Name.IndexOf('.') >= 0))
                return true;

            simpleGenericParameters = true;
            return false;
        }

        internal TypeSearchInfo(
            string name,
            string fullName,
            string assemblyName,
            bool isGenericType,
            bool isNested,
            ReflectTypeKind kind)
        {
            Name = name;
            FullName = fullName;
            AssemblyName = assemblyName;
            IsGenericType = isGenericType;
            IsNested = isNested;
            Kind = kind;
        }
    }
}
