#nullable enable

using System;
using System.Reflection;

namespace Conduit
{
    /// <summary>Identifies inherited declarations without confusing display names with type identity.</summary>
    readonly struct MemberSignature : IEquatable<MemberSignature>
    {
        readonly MemberTypes kind;
        readonly string name;
        readonly Type? returnType;
        readonly int genericArity;
        readonly ParameterInfo[] parameters;

        internal MemberSignature(MemberInfo member)
        {
            kind = member.MemberType;
            name = member.Name;
            returnType = null;
            genericArity = 0;
            parameters = Array.Empty<ParameterInfo>();
            if (member is MethodInfo method)
            {
                // overrides retain their original slot, including covariant return types.
                if (method.IsVirtual)
                    method = method.GetBaseDefinition();
                returnType = SignatureType.Of(method.ReturnParameter);
                genericArity = method.IsGenericMethod ? method.GetGenericArguments().Length : 0;
                parameters = method.GetParameters();
            }
            else if (member is ConstructorInfo constructor)
                parameters = constructor.GetParameters();
            else if (member is PropertyInfo property)
                parameters = property.GetIndexParameters();
        }

        public bool Equals(MemberSignature other)
        {
            if (kind != other.kind || name != other.name || genericArity != other.genericArity
                || parameters.Length != other.parameters.Length || !SignatureType.Matches(returnType, other.returnType))
                return false;
            for (int index = 0; index < parameters.Length; index++)
                if (!SignatureType.Matches(SignatureType.Of(parameters[index]), SignatureType.Of(other.parameters[index])))
                    return false;
            return true;
        }

        public override bool Equals(object? value) => value is MemberSignature other && Equals(other);

        // equal signatures can use different generic parameter objects, so their type hashes cannot be included.
        public override int GetHashCode() => HashCode.Combine(kind, name, genericArity, parameters.Length);
    }
}
