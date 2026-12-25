#nullable enable

using System;
using System.Reflection;

namespace Conduit
{
    /// <summary>Reads the type of a member or parameter with everything that its C# declaration shows.</summary>
    /// <remarks>On .NET, the usual properties omit the calling conventions of function pointers.</remarks>
    static class SignatureType
    {
        internal static Type Of(FieldInfo field)
#if ENABLE_CORECLR
            => HasFunctionPointer(field.FieldType) ? field.GetModifiedFieldType() : field.FieldType;
#else
            => field.FieldType;
#endif

        internal static Type Of(PropertyInfo property)
#if ENABLE_CORECLR
            => HasFunctionPointer(property.PropertyType) ? property.GetModifiedPropertyType() : property.PropertyType;
#else
            => property.PropertyType;
#endif

        internal static Type Of(ParameterInfo parameter)
#if ENABLE_CORECLR
            => HasFunctionPointer(parameter.ParameterType) ? parameter.GetModifiedParameterType() : parameter.ParameterType;
#else
            => parameter.ParameterType;
#endif

        internal static bool HasFunctionPointer(Type type)
            => FunctionPointers.IsFunctionPointer(type)
               || type.HasElementType && HasFunctionPointer(type.GetElementType()!)
               || Array.Exists(type.GenericTypeArguments, HasFunctionPointer);

        internal static bool Matches(Type? left, Type? right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left is null || right is null)
                return false;
            if (left.HasElementType || right.HasElementType)
                return left.HasElementType && right.HasElementType
                       && left.IsByRef == right.IsByRef
                       && left.IsPointer == right.IsPointer
                       && left.IsArray == right.IsArray
                       && (!left.IsArray || left.GetArrayRank() == right.GetArrayRank() && left.IsSZArray == right.IsSZArray)
                       && Matches(left.GetElementType(), right.GetElementType());

            // Mono reports different function-pointer signatures through the same fake managed class.
            if (FunctionPointers.IsFunctionPointer(left) || FunctionPointers.IsFunctionPointer(right))
                return FunctionPointers.IsFunctionPointer(left) && FunctionPointers.IsFunctionPointer(right)
                       && FunctionPointers.Match(left, right);

            var (a, b) = (left.UnderlyingSystemType, right.UnderlyingSystemType);
            // Renaming a method's generic parameter does not change its signature: M<T>(T) equals M<U>(U).
            if (a.IsGenericParameter || b.IsGenericParameter)
                return a == b || a.IsGenericParameter && b.IsGenericParameter
                       && a.DeclaringMethod != null && b.DeclaringMethod != null
                       && a.GenericParameterPosition == b.GenericParameterPosition;
            if (!a.IsConstructedGenericType || !b.IsConstructedGenericType)
                return a == b;
            if (a.GetGenericTypeDefinition() != b.GetGenericTypeDefinition())
                return false;

            var first = left.GenericTypeArguments;
            var second = right.GenericTypeArguments;
            for (int i = 0; i < first.Length; i++)
                if (!Matches(first[i], second[i]))
                    return false;
            return true;
        }
    }
}
