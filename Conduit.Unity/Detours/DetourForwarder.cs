#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace Conduit
{
    /// <summary>Gives a static replacement the native signature of an instance method that returns a struct.</summary>
    /// <remarks>
    /// Mono and .NET can return a struct through a hidden pointer. It comes after the receiver of an instance method,
    /// but before all parameters of a static one. Only Mono makes an exception, if the first parameter is a class.
    /// </remarks>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class DetourForwarder
    {
        static readonly Lazy<ModuleBuilder> module = new(static () => AssemblyBuilder
            .DefineDynamicAssembly(new AssemblyName("ConduitDetour_Forwarders"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("Forwarders"));

        /// <summary>Returns the replacement, or an instance method that calls it if the native signatures can differ.</summary>
        internal static MethodInfo MatchTarget(MethodInfo target, MethodInfo replacement)
        {
            var result = target.ReturnType;
            if (target.IsStatic || !result.IsValueType || result.IsPrimitive || result == typeof(void))
                return replacement;

#if ENABLE_CORECLR
            // GetFunctionPointer can return a lazy stub. Fail here, not on the first forwarded call.
            System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(replacement.MethodHandle);
#endif
            result = GetEmittedType(result);
            var parameters = replacement.GetParameters().Select(static parameter => GetEmittedType(parameter.ParameterType)).ToArray();
            var type = module.Value.DefineType(
                "Forwarder" + Guid.NewGuid().ToString("N"),
                TypeAttributes.Public | TypeAttributes.Sealed,
                target.DeclaringType!.IsValueType ? typeof(ValueType) : typeof(object)
            );
            var il = type.DefineMethod("Invoke", MethodAttributes.Public, result, parameters.Skip(1).ToArray()).GetILGenerator();
            for (var index = 0; index < parameters.Length; index++)
                il.Emit(OpCodes.Ldarg, (short)index);
            // a call by address needs no access to a private replacement
            il.Emit(OpCodes.Ldc_I8, (long)replacement.MethodHandle.GetFunctionPointer());
            il.Emit(OpCodes.Conv_I);
            il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, result, parameters, null);
            il.Emit(OpCodes.Ret);
            return type.CreateType()!.GetMethod("Invoke")!;
        }

        // Reflection.Emit cannot write function-pointer types, not even as part of other types. native code sees no difference between these.
        static Type GetEmittedType(Type type)
            => FunctionPointers.IsFunctionPointer(type) || type.IsPointer ? typeof(IntPtr)
                : type.IsByRef ? GetEmittedType(type.GetElementType()!).MakeByRefType()
                : !type.IsValueType ? typeof(object)
                : !SignatureType.HasFunctionPointer(type) ? type
                : throw new NotSupportedException(
                    "A method that returns a struct cannot be detoured if a generic struct in its signature contains function pointers.");
    }
}
