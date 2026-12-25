#if ENABLE_CORECLR
#nullable enable

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Conduit
{
    /// <summary>Finds the native body that .NET currently runs for a method.</summary>
    /// <remarks>
    /// Methods of scripts and packages have one body for as long as they are loaded. Methods of Unity and .NET start with
    /// a quickly compiled body, and .NET replaces it once they were called often. Their entry point is a stub, but compiled
    /// callers read the address of the current body from the stub's data. So only a patch of the body reaches every call.
    /// The stubs are described in thunktemplates.asm and precode.h in the source of .NET.
    /// </remarks>
    static unsafe class JitCompiler
    {
        // bodies start at a multiple of 16 bytes, and the header of the next one takes 8 bytes before that
        const int GuaranteedSize = 8;

        /// <summary>The IL size of the largest method that .NET inlines without AggressiveInlining.</summary>
        internal const int MaxInlinedSize = 100;

        internal static bool IsSupported => true;

        internal static JitCode GetCode(MethodBase method)
        {
            if (method.ContainsGenericParameters)
                throw new NotSupportedException("Generic method code cannot be detoured.");

            method.MethodHandle.GetFunctionPointer(); // creates the stub of a virtual method, because the compilation only updates existing ones
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
            var entry = (byte*)method.MethodHandle.GetFunctionPointer();
            if (method is { IsVirtual: true, DeclaringType: { IsValueType: true } })
                entry = GetUnboxedEntry(SkipStubs(entry, method));
            var body = SkipStubs(entry, method);
            return new((IntPtr)body, GuaranteedSize, canMove: body != entry);
        }

        // the method of a struct is virtual when it can be called on a boxed one. a stub skips the object header then.
        static byte* GetUnboxedEntry(byte* code)
        {
            // add <first argument>, 8; mov rax, <entry>; jmp rax
            var argument = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? 0xc1 : 0xc7;
            if (code[0] != 0x48 || code[1] != 0x83 || code[2] != argument || code[3] != 8 || code[4] != 0x48 || code[5] != 0xb8)
                throw new NotSupportedException(".NET returned an unknown entry point for a struct method.");
            return *(byte**)(code + 6);
        }

        static byte* SkipStubs(byte* code, MethodBase method)
        {
            while (true)
            {
                byte* target;
                // jmp [target]; mov r10, [method]; jmp [compile]
                if (code[0] == 0xff && code[1] == 0x25 && code[6] == 0x4c && code[7] == 0x8b && code[8] == 0x15 && code[13] == 0xff && code[14] == 0x25)
                    target = ReadAddress(code + 2);
                // mov rax, [remaining calls]; dec word [rax]; je +6; jmp [target]
                else if (code[0] == 0x48 && code[1] == 0x8b && code[2] == 0x05 && code[7] == 0x66 && code[8] == 0xff && code[9] == 0x08
                         && code[10] == 0x74 && code[11] == 0x06 && code[12] == 0xff && code[13] == 0x25)
                    target = ReadAddress(code + 14);
                else
                    return code;

                if (target == code + 6)
                    throw new InvalidOperationException($".NET did not compile `{method}`.");
                code = target;
            }
        }

        // the operand is relative to its end, which is also the end of the jump
        static byte* ReadAddress(byte* operand) => *(byte**)(operand + sizeof(int) + *(int*)operand);
    }
}
#endif
