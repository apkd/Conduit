#nullable enable

using System.Globalization;

namespace Conduit
{
    /// <summary>Protects text from JsonUtility, which cuts strings at NUL, drops other control characters and loses the character after an unpaired surrogate.</summary>
    static class BridgeText
    {
        /// <summary>Escapes a result in place. Escaped text stays the same when a stored result is sent again.</summary>
        internal static void Escape(BridgeCommandResult result)
        {
            result.logs = Escape(result.logs)!;
            result.background_logs = Escape(result.background_logs);
            result.display_name = Escape(result.display_name);
            result.return_value = Escape(result.return_value);
            result.diagnostic = Escape(result.diagnostic);
            if (result.exception is { } exception)
            {
                exception.message = Escape(exception.message)!;
                exception.stack_trace = Escape(exception.stack_trace);
            }
        }

        internal static string? Escape(string? text)
        {
            if (text == null)
                return null;

            var index = 0;
            while (index < text.Length && !IsUnsafe(text, index))
                index++;
            if (index == text.Length)
                return text;

            using var pooledBuilder = BridgeStringBuilderPool.Rent(out var builder, text.Length + 16);
            builder.Append(text, 0, index);
            for (; index < text.Length; index++)
                if (!IsUnsafe(text, index))
                    builder.Append(text[index]);
                else if (text[index] == '\0')
                    builder.Append("\\0");
                else
                    builder.Append("\\u").Append(((int)text[index]).ToString("x4", CultureInfo.InvariantCulture));
            return builder.ToString();
        }

        static bool IsUnsafe(string text, int index)
            => text[index] switch
            {
                '\t' or '\n' or '\r' => false,
                < ' ' => true,
                >= '\ud800' and <= '\udbff' => index + 1 == text.Length || !char.IsLowSurrogate(text[index + 1]),
                >= '\udc00' and <= '\udfff' => index == 0 || !char.IsHighSurrogate(text[index - 1]),
                _ => false,
            };
    }
}
