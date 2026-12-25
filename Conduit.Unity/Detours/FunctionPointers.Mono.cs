#if !ENABLE_CORECLR
#nullable enable

using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Conduit
{
    /// <summary>Recovers function-pointer signatures that Unity Mono hides behind MonoFNPtrFakeClass.</summary>
    /// <remarks>
    /// Managed reflection exposes these parameters as the same placeholder class, losing the distinctions
    /// needed for generated C# and detour validation. Read the native MonoType signature to retain parameter
    /// types, calling conventions, and by-reference modifiers. Native access stays in this helper.
    /// </remarks>
    static class FunctionPointers
    {
        enum SignaturePosition { Parameter, Return }

        const int FunctionPointerTypeCode = 27;
        static readonly Lazy<Exports> exports = new(CreateExports);

        public static bool IsFunctionPointer(Type type)
            => type.FullName == "System.MonoFNPtrFakeClass";

        internal static bool Match(Type left, Type right)
        {
            var api = exports.Value;
            // compare native metadata, not formatted names that could hide distinct types from different assemblies.
            var leftSignature = api.TypeGetSignature(left.TypeHandle.Value);
            var rightSignature = api.TypeGetSignature(right.TypeHandle.Value);
            return api.SignaturesEqual(leftSignature, rightSignature) != 0
                   && api.SignatureGetCallConvention(leftSignature) == api.SignatureGetCallConvention(rightSignature);
        }

        /// <param name="formatType">Not used, because Mono does not provide the types in the signature as reflection objects.</param>
        public static string Format(Type type, Func<Type, string> formatType)
        {
            var api = exports.Value;
            var monoType = type.TypeHandle.Value;
            if (api.TypeGetType(monoType) != FunctionPointerTypeCode)
                throw new InvalidOperationException($"`{type}` is not a Mono function-pointer type.");

            return FormatFunctionPointer(monoType, api);
        }

        public static string? GetUnsupportedReason(Type type)
        {
            var api = exports.Value;
            return GetUnsupportedReason(type.TypeHandle.Value, api);
        }

        static string? GetUnsupportedReason(IntPtr monoType, Exports api)
        {
            if (monoType == IntPtr.Zero)
                return "Mono returned an incomplete function-pointer signature";
            if (api.TypeGetType(monoType) != FunctionPointerTypeCode)
                return null;

            var signature = api.TypeGetSignature(monoType);
            if (signature == IntPtr.Zero)
                return "Mono did not expose the function-pointer signature";
            if (api.SignatureGetCallConvention(signature) == 5)
                return "varargs function pointers are not supported";

            var iterator = IntPtr.Zero;
            for (uint index = 0, count = api.SignatureGetParameterCount(signature); index < count; index++)
            {
                var reason = GetUnsupportedReason(api.SignatureGetParameters(signature, ref iterator), api);
                if (reason != null)
                    return reason;
            }

            return GetUnsupportedReason(api.SignatureGetReturnType(signature), api);
        }

        static string FormatFunctionPointer(IntPtr monoType, Exports api)
        {
            var signature = api.TypeGetSignature(monoType);
            if (signature == IntPtr.Zero)
                throw new InvalidOperationException("Mono did not expose the function-pointer signature.");

            var builder = new StringBuilder("delegate*");
            AppendCallingConvention(builder, api.SignatureGetCallConvention(signature));
            builder.Append('<');

            uint parameterCount = api.SignatureGetParameterCount(signature);
            var iterator = IntPtr.Zero;
            for (uint index = 0; index < parameterCount; index++)
            {
                if (index > 0)
                    builder.Append(", ");

                var parameter = api.SignatureGetParameters(signature, ref iterator);
                if (parameter == IntPtr.Zero)
                    throw new InvalidOperationException("Mono returned an incomplete function-pointer signature.");
                AppendSignatureType(builder, parameter, SignaturePosition.Parameter, api);
            }

            if (parameterCount > 0)
                builder.Append(", ");
            AppendSignatureType(builder, api.SignatureGetReturnType(signature), SignaturePosition.Return, api);
            return builder.Append('>').ToString();
        }

        static void AppendCallingConvention(StringBuilder builder, uint convention)
        {
            switch (convention)
            {
                case 0:
                    return;
                case 1:
                    builder.Append(" unmanaged[Cdecl]");
                    return;
                case 2:
                    builder.Append(" unmanaged[Stdcall]");
                    return;
                case 3:
                    builder.Append(" unmanaged[Thiscall]");
                    return;
                case 4:
                    builder.Append(" unmanaged[Fastcall]");
                    return;
                case 5:
                    builder.Append(" managed /* vararg */");
                    return;
                default:
                    builder.Append(" unmanaged");
                    return;
            }
        }

        static void AppendSignatureType(StringBuilder builder, IntPtr monoType, SignaturePosition position, Exports api)
        {
            if (monoType == IntPtr.Zero)
                throw new InvalidOperationException("Mono returned a null signature type.");

            if (api.TypeIsByRef(monoType) != 0)
                builder.Append(ByRefPrefix(monoType, position, api));

            if (api.TypeGetType(monoType) == FunctionPointerTypeCode)
            {
                builder.Append(FormatFunctionPointer(monoType, api));
                return;
            }

            builder.Append(FormatManagedTypeName(api.GetTypeName(monoType)));
        }

        static string ByRefPrefix(IntPtr monoType, SignaturePosition position, Exports api)
        {
            // mono_type_get_modifiers is a stub. Read MonoTypeWithModifiers (metadata-internals.h):
            // the first flag after the type code is has_cmods, followed by the aligned aggregate flag and union.
            int word = IntPtr.Size;
            if ((Marshal.ReadByte(monoType, word + 3) & 1) == 0)
                return "ref ";

            var aggregate = Marshal.ReadInt32(monoType, 2 * word) != 0;
            var mods = monoType + 3 * word;
            if (aggregate)
                mods = Marshal.ReadIntPtr(mods);
            int count = Marshal.ReadByte(mods);
            for (int index = 0; index < count; index++)
            {
                switch (ModifierName(index))
                {
                    case "System.Runtime.InteropServices.OutAttribute":
                        return "out ";
                    case "System.Runtime.CompilerServices.RequiresLocationAttribute":
                        return "ref readonly ";
                    case "System.Runtime.CompilerServices.IsReadOnlyAttribute":
                    case "System.Runtime.InteropServices.InAttribute":
                        return position == SignaturePosition.Return ? "ref readonly " : "in ";
                }
            }
            return "ref ";

            string? ModifierName(int index)
            {
                // Inflated generic signatures store resolved types. Ordinary signatures store image
                // tokens with the low bit reserved for the required/optional flag (metadata.h).
                if (aggregate)
                    return api.GetTypeName(Marshal.ReadIntPtr(mods, (2 + 2 * index) * word));
                var token = Marshal.ReadInt32(mods, 2 * word + index * sizeof(int)) >> 1;
                var modifier = api.ClassGet(Marshal.ReadIntPtr(mods, word), token);
                return modifier == IntPtr.Zero ? null
                    : Marshal.PtrToStringAnsi(api.ClassGetNamespace(modifier)) + "." + Marshal.PtrToStringAnsi(api.ClassGetName(modifier));
            }
        }

        static string FormatManagedTypeName(string name)
        {
            int index = 0;
            return ParseType();

            string ParseType()
            {
                int start = index;
                while (index < name.Length && name[index] is not ('[' or ']' or ',' or '*' or '&'))
                    index++;

                var token = name.Substring(start, index - start).Replace('+', '.');
                int tick = token.LastIndexOf('`');
                // mono writes constructed types with metadata arity and bracketed arguments.
                // parse recursively so nested generic arguments become valid C# rather than string replacements.
                var bareToken = tick < 0 ? token : token.Substring(0, tick);
                var builder = new StringBuilder(Alias(bareToken));
                if (tick >= 0 && index < name.Length && name[index] == '[')
                {
                    index++;
                    builder.Append('<');
                    builder.Append(ParseType());
                    while (index < name.Length && name[index] == ',')
                    {
                        index++;
                        while (index < name.Length && char.IsWhiteSpace(name[index]))
                            index++;
                        builder.Append(", ").Append(ParseType());
                    }

                    if (index < name.Length && name[index] == ']')
                        index++;
                    builder.Append('>');
                }

                // Array ranks and pointers follow the whole type, including its generic arguments.
                while (index < name.Length && name[index] is '[' or '*' or '&')
                {
                    if (name[index] == '*')
                        builder.Append('*');
                    else if (name[index] == '[')
                    {
                        int end = name.IndexOf(']', index);
                        if (end < 0)
                            break;
                        builder.Append(name, index, end - index + 1);
                        index = end;
                    }
                    index++;
                }
                return builder.ToString();
            }
        }

        static string Alias(string name)
            => name switch
            {
                "System.Void"    => "void",
                "System.Boolean" => "bool",
                "System.Byte"    => "byte",
                "System.SByte"   => "sbyte",
                "System.Char"    => "char",
                "System.Decimal" => "decimal",
                "System.Double"  => "double",
                "System.Single"  => "float",
                "System.Int32"   => "int",
                "System.UInt32"  => "uint",
                "System.Int64"   => "long",
                "System.UInt64"  => "ulong",
                "System.Object"  => "object",
                "System.Int16"   => "short",
                "System.UInt16"  => "ushort",
                "System.String"  => "string",
                "System.IntPtr"  => "nint",
                "System.UIntPtr" => "nuint",
                _                => CSharpIdentifier.EscapeQualified(name),
            };

        static Exports CreateExports()
            => new(
                NativeSymbols.Resolve<MonoTypeGetSignature>("mono_type_get_signature"),
                NativeSymbols.Resolve<MonoSignaturesEqual>("mono_metadata_signature_equal"),
                NativeSymbols.Resolve<MonoSignatureGetReturnType>("mono_signature_get_return_type"),
                NativeSymbols.Resolve<MonoSignatureGetParameters>("mono_signature_get_params"),
                NativeSymbols.Resolve<MonoSignatureGetParameterCount>("mono_signature_get_param_count"),
                NativeSymbols.Resolve<MonoSignatureGetCallConvention>("mono_signature_get_call_conv"),
                NativeSymbols.Resolve<MonoTypeGetType>("mono_type_get_type"),
                NativeSymbols.Resolve<MonoTypeIsByRef>("mono_type_is_byref"),
                NativeSymbols.Resolve<MonoTypeGetNameFull>("mono_type_get_name_full"),
                NativeSymbols.Resolve<MonoClassGet>("mono_class_get"),
                NativeSymbols.Resolve<MonoClassGetName>("mono_class_get_name"),
                NativeSymbols.Resolve<MonoClassGetNamespace>("mono_class_get_namespace"),
                NativeSymbols.Resolve<MonoFree>("mono_free")
            );

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr MonoTypeGetSignature(IntPtr type);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int MonoSignaturesEqual(IntPtr left, IntPtr right);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr MonoSignatureGetReturnType(IntPtr signature);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr MonoSignatureGetParameters(IntPtr signature, ref IntPtr iterator);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate uint MonoSignatureGetParameterCount(IntPtr signature);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate uint MonoSignatureGetCallConvention(IntPtr signature);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int MonoTypeGetType(IntPtr type);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int MonoTypeIsByRef(IntPtr type);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr MonoTypeGetNameFull(IntPtr type, int format);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr MonoClassGet(IntPtr image, int token);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr MonoClassGetName(IntPtr @class);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr MonoClassGetNamespace(IntPtr @class);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void MonoFree(IntPtr memory);

        sealed class Exports
        {
            readonly MonoTypeGetNameFull typeGetNameFull;
            readonly MonoFree free;

            internal Exports(
                MonoTypeGetSignature typeGetSignature,
                MonoSignaturesEqual signaturesEqual,
                MonoSignatureGetReturnType signatureGetReturnType,
                MonoSignatureGetParameters signatureGetParameters,
                MonoSignatureGetParameterCount signatureGetParameterCount,
                MonoSignatureGetCallConvention signatureGetCallConvention,
                MonoTypeGetType typeGetType,
                MonoTypeIsByRef typeIsByRef,
                MonoTypeGetNameFull typeGetNameFull,
                MonoClassGet classGet,
                MonoClassGetName classGetName,
                MonoClassGetNamespace classGetNamespace,
                MonoFree free)
            {
                TypeGetSignature = typeGetSignature;
                SignaturesEqual = signaturesEqual;
                SignatureGetReturnType = signatureGetReturnType;
                SignatureGetParameters = signatureGetParameters;
                SignatureGetParameterCount = signatureGetParameterCount;
                SignatureGetCallConvention = signatureGetCallConvention;
                TypeGetType = typeGetType;
                TypeIsByRef = typeIsByRef;
                this.typeGetNameFull = typeGetNameFull;
                ClassGet = classGet;
                ClassGetName = classGetName;
                ClassGetNamespace = classGetNamespace;
                this.free = free;
            }

            internal MonoTypeGetSignature TypeGetSignature { get; }
            internal MonoSignaturesEqual SignaturesEqual { get; }
            internal MonoSignatureGetReturnType SignatureGetReturnType { get; }
            internal MonoSignatureGetParameters SignatureGetParameters { get; }
            internal MonoSignatureGetParameterCount SignatureGetParameterCount { get; }
            internal MonoSignatureGetCallConvention SignatureGetCallConvention { get; }
            internal MonoTypeGetType TypeGetType { get; }
            internal MonoTypeIsByRef TypeIsByRef { get; }
            internal MonoClassGet ClassGet { get; }
            internal MonoClassGetName ClassGetName { get; }
            internal MonoClassGetNamespace ClassGetNamespace { get; }

            internal string GetTypeName(IntPtr type)
            {
                var pointer = typeGetNameFull(type, 1);
                if (pointer == IntPtr.Zero)
                    throw new InvalidOperationException("Mono did not expose a signature type name.");

                try
                {
                    return Marshal.PtrToStringAnsi(pointer) ?? string.Empty;
                }
                finally
                {
                    free(pointer); // Mono owns the allocator for this returned UTF-8 name
                }
            }
        }
    }
}
#endif
