#nullable enable

using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Conduit
{
    static class BurstOutputFormatter
    {
        static readonly Regex burstError = new(@"^.*\(\d+,\d+\):\sBurst\serror", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        static readonly Regex burstDiagnostic = new(@"(?m)^(?:.*\(\d+,\d+\):\s*)?Burst\s+(?:warning|error)\s+BC\d+\s*:", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        static readonly Regex ignoredBurstWarning = new(@"(?m)^(?:.*\(\d+,\d+\):\s*)?Burst\s+warning\s+BC1371\s*:", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        internal static bool ShouldSuppressBurstDiagnostic(string message) =>
            !string.IsNullOrEmpty(message) && ignoredBurstWarning.IsMatch(message);

        internal static bool IsBurstDiagnostic(string message) =>
            !string.IsNullOrEmpty(message)
            && (burstDiagnostic.IsMatch(message)
                || message.Contains("InvalidOperationException: Burst failed to compile", StringComparison.Ordinal)
                || message.Contains("BuildFailedException: Burst compiler failed running", StringComparison.Ordinal)
                || message.Contains("Unexpected exception Burst.Compiler.", StringComparison.Ordinal)
                || message.Contains("Burst.Compiler.", StringComparison.Ordinal) && message.Contains("Exception:", StringComparison.Ordinal));

        internal static string SimplifyBurstDiagnostic(string diagnostic)
        {
            var lines = SplitLines(diagnostic);
            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            builder.EnsureCapacity(diagnostic.Length);
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                    builder.Append('\n');
                builder.Append(BurstSymbolFormatter.CleanDiagnosticLine(lines[i]));
            }

            return builder.ToString();
        }

        internal static string[] SplitLines(string text)
        {
            if (text.IndexOf('\r') < 0)
                return text.Split('\n');

            var lineCount = 1;
            for (var index = 0; index < text.Length; ++index)
            {
                if (text[index] == '\r')
                {
                    ++lineCount;
                    if (index + 1 < text.Length && text[index + 1] == '\n')
                        ++index;
                }
                else if (text[index] == '\n')
                    ++lineCount;
            }

            var lines = new string[lineCount];
            var lineIndex = 0;
            var lineStart = 0;
            for (var index = 0; index < text.Length; ++index)
            {
                if (text[index] is not ('\r' or '\n'))
                    continue;

                lines[lineIndex++] = text.Substring(lineStart, index - lineStart);
                if (text[index] == '\r'
                    && index + 1 < text.Length
                    && text[index + 1] == '\n')
                    ++index;
                lineStart = index + 1;
            }

            lines[lineIndex] = text.Substring(lineStart);
            return lines;
        }

        internal static string FirstLine(string text)
        {
            var carriageReturn = text.IndexOf('\r');
            var lineFeed = text.IndexOf('\n');
            var end = carriageReturn < 0
                ? lineFeed
                : lineFeed < 0
                    ? carriageReturn
                    : Math.Min(carriageReturn, lineFeed);
            return (end < 0 ? text : text[..end]).Trim();
        }

        internal static bool IsBurstError(string disassembly) =>
            disassembly.StartsWith("Failed to compile:", StringComparison.Ordinal)
            || disassembly.StartsWith("Unable to compile method", StringComparison.Ordinal)
            || burstError.IsMatch(disassembly);

        internal static string BuildEmptyDisassemblyDiagnostic(BurstTarget target)
            => BuildEmptyOutputDiagnostic(target, "assembly");

        internal static string BuildEmptyOutputDiagnostic(BurstTarget target, string outputName) =>
            $"Failed to compile `{BurstSymbolFormatter.CleanDisplayName(target.DisplayName)}`: Burst returned no {outputName.ToLowerInvariant()} or diagnostic text.";
    }
}
