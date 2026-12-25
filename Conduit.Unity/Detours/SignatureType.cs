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
    }
}
