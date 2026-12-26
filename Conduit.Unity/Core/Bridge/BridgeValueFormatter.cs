#nullable enable

using System;
using System.Collections;
using System.Globalization;
using System.Text;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Conduit
{
    /// <summary>Formats execute-code values consistently in the Editor and player.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class BridgeValueFormatter
    {
        const int MaxDepth = 8;
        const int MaxCollectionItems = 1024;
        [ThreadStatic] static Formatter? reusableFormatter;

        internal static string? Format(object? value)
        {
            if (value == null)
                return null;

            if (value is not (IDictionary or IEnumerable) || value is string)
                return FormatSimple(value);

            var formatter = reusableFormatter ?? new();
            reusableFormatter = null;
            try
            {
                return formatter.Format(value, 0);
            }
            finally
            {
                formatter.Reset();
                reusableFormatter ??= formatter;
            }
        }

        static string FormatSimple(object value)
        {
            try
            {
                return value switch
                {
                    string text => text,
                    char character => character.ToString(),
                    bool boolean => boolean ? "true" : "false",
                    Enum enumeration => enumeration.ToString(),
                    sbyte or byte or short or ushort or int or uint or long or ulong
                        or float or double or decimal => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
                    Object unityObject => FormatUnityObject(unityObject),
                    IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
                    _ => value.ToString() ?? string.Empty,
                };
            }
            catch (Exception exception)
            {
                return FormatFailure(value, exception);
            }
        }

        // the snippet already ran, so a value that cannot be printed must not look like a failed snippet.
        static string FormatFailure(object value, Exception exception)
            => $"<{value.GetType().Name}: formatting threw {exception.GetType().Name}: {exception.Message}>";

        sealed class Formatter
        {
            readonly object?[] ancestors = new object?[MaxDepth];
            int remainingItems = MaxCollectionItems;

            internal string Format(object? value, int depth)
            {
                using var pooledBuilder = BridgeStringBuilderPool.Rent(out var builder, 256);
                AppendValue(builder, value, depth);
                return builder.ToString();
            }

            internal void Reset()
                => remainingItems = MaxCollectionItems;

            void AppendValue(StringBuilder builder, object? value, int depth)
            {
                if (value == null)
                {
                    builder.Append("null");
                    return;
                }

                switch (value)
                {
                    case string text:
                        builder.Append(text);
                        break;
                    case IDictionary dictionary:
                        AppendDictionary(builder, dictionary, depth);
                        break;
                    case IEnumerable sequence:
                        AppendSequence(builder, sequence, depth);
                        break;
                    default:
                        builder.Append(FormatSimple(value));
                        break;
                }
            }

            void AppendDictionary(StringBuilder builder, IDictionary dictionary, int depth)
            {
                if (depth >= MaxDepth)
                {
                    builder.Append('…');
                    return;
                }
                if (!TryPushAncestor(dictionary, depth))
                {
                    builder.Append("<cycle>");
                    return;
                }

                var first = true;
                try
                {
                    builder.Append('{');
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        if (!TryTakeItem(builder, first))
                            break;

                        if (!first)
                            builder.Append(", ");
                        AppendValue(builder, entry.Key, depth + 1);
                        builder.Append(": ");
                        AppendValue(builder, entry.Value, depth + 1);
                        first = false;
                    }
                }
                catch (Exception exception)
                {
                    AppendFailure(builder, dictionary, exception, first);
                }
                finally
                {
                    ancestors[depth] = null;
                }

                builder.Append('}');
            }

            void AppendSequence(StringBuilder builder, IEnumerable sequence, int depth)
            {
                if (depth >= MaxDepth)
                {
                    builder.Append('…');
                    return;
                }
                if (!TryPushAncestor(sequence, depth))
                {
                    builder.Append("<cycle>");
                    return;
                }

                var first = true;
                try
                {
                    builder.Append('[');
                    foreach (var item in sequence)
                    {
                        if (!TryTakeItem(builder, first))
                            break;

                        if (!first)
                            builder.Append(", ");
                        AppendValue(builder, item, depth + 1);
                        first = false;
                    }
                }
                catch (Exception exception)
                {
                    AppendFailure(builder, sequence, exception, first);
                }
                finally
                {
                    ancestors[depth] = null;
                }

                builder.Append(']');
            }

            static void AppendFailure(StringBuilder builder, object value, Exception exception, bool first)
                => builder.Append(first ? string.Empty : ", ").Append(FormatFailure(value, exception));

            bool TryPushAncestor(object value, int depth)
            {
                for (var index = 0; index < depth; index++)
                    if (ReferenceEquals(ancestors[index], value))
                        return false;

                ancestors[depth] = value;
                return true;
            }

            bool TryTakeItem(StringBuilder builder, bool first)
            {
                if (remainingItems > 0)
                {
                    remainingItems--;
                    return true;
                }

                if (!first)
                    builder.Append(", ");
                builder.Append('…');
                return false;
            }
        }

        static string FormatUnityObject(Object target)
        {
            if (!target)
                return "null";

            var name = target.name.Replace("\\", "\\\\").Replace("\"", "\\\"");
            return $"{target.GetType().Name} \"{name}\" [{BridgeObjectId.Format(target)}]";
        }

    }
}
