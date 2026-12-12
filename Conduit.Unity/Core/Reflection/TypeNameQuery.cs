#nullable enable

using System;

namespace Conduit
{
    readonly struct TypeNameQuery
    {
        internal readonly string Text;
        internal readonly Type? Alias;
        readonly bool hasGenericDisplay;
        readonly bool hasGenericEnd;
        readonly bool hasNestedDisplay;
        readonly string? displayFragment;
        readonly string? beforeComma;

        internal TypeNameQuery(string text)
        {
            Text = text;
            Alias = ReflectionTypeAliases.Resolve(text);
            hasGenericDisplay = text.IndexOf('<') >= 0;
            hasGenericEnd = text.IndexOf('>') >= 0;
            hasNestedDisplay = text.IndexOf('.') >= 0;
            displayFragment = hasNestedDisplay ? LongestIdentifierFragment(text) : null;
            int comma = text.IndexOf(',');
            beforeComma = comma < 0 ? null : text[..comma];
        }

        internal bool CanMatchDisplayName(Type type, TypeSearchInfo info)
        {
            if (hasGenericDisplay && info.IsGenericType)
                return true;
            if (!hasNestedDisplay || !info.IsNested)
                return false;

            // Without angle brackets a dotted substring cannot cross a generic argument boundary.
            return displayFragment == null
                   || info.FullName.IndexOf(displayFragment, StringComparison.OrdinalIgnoreCase) >= 0
                   || info.IsGenericType && (hasGenericEnd || info.CanIntroduceDots(type));
        }

        internal string? AssemblyQualifiedName(TypeSearchInfo info)
        {
            if (beforeComma == null)
                return null;

            // A comma in the metadata itself need not be the separator.
            if (!info.FullName.EndsWith(beforeComma, StringComparison.OrdinalIgnoreCase)
                && info.FullName.IndexOf(',') < 0 && info.AssemblyName.IndexOf(',') < 0)
                return null;

            return $"{info.FullName}, {info.AssemblyName}";
        }

        // Dots, CLR escaping and C# keyword escapes leave identifier runs intact.
        static string? LongestIdentifierFragment(string text)
        {
            int start = 0, longest = 0, length = 0;
            for (int i = 0; i <= text.Length; i++)
            {
                if (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                    continue;

                if (i - start > length)
                {
                    longest = start;
                    length = i - start;
                }
                start = i + 1;
            }
            return length == 0 ? null : text.Substring(longest, length);
        }
    }
}
