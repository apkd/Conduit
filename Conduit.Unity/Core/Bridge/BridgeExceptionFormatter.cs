#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Conduit
{
    /// <summary>Builds compact, stable exception details for bridge results.</summary>
    static class BridgeExceptionFormatter
    {
        const string TargetInvocationDiagnostic = "Exception has been thrown by the target of an invocation.";
        const int MaxCycleLength = 8;
        const int MinCollapsedRepeats = 4;
        const int LeadingFrameLimit = 40;
        const int TrailingFrameLimit = 10;
        // exceptions end frames with "[0x00012] in File.cs:12", while Unity's log callback writes "(at File.cs:12)".
        static readonly Regex stackTraceFilePattern = new(
            @"\s*(?:\[0x[0-9a-fA-F]+\]\s+in\s+(?<file>.+?)(?::line\s+|:)(?<line>\d+)|\(at\s+(?<file>.+):(?<line>\d+)\))\s*$",
            RegexOptions.Compiled
        );
        static readonly Regex runtimeLocationPattern = new(@"\s*\(<[^>]+>:\d+\)\s*$", RegexOptions.Compiled);
        static readonly Regex stateMachineFramePattern = new(@"^(?<type>.+)/<(?<method>.+)>d(?:__\d+)?:MoveNext$", RegexOptions.Compiled);
        static readonly Regex localFunctionNamePattern = new(@"^<(?<outer>[^>]+)>g__(?<local>[^|]+)\|[\d_]+$", RegexOptions.Compiled);

        internal static BridgeExceptionInfo ToInfo(Exception exception)
        {
            var effective = UnwrapTargetInvocationException(exception);
            return new()
            {
                type = SimplifyTypeName(effective.GetType().FullName ?? effective.GetType().Name),
                message = NormalizeUserFacingText(effective.Message) ?? string.Empty,
                stack_trace = SimplifyStackTrace(effective.StackTrace, keepSnippetLocations: true),
            };
        }

        internal static Exception UnwrapTargetInvocationException(Exception exception)
            => exception is TargetInvocationException { InnerException: { } inner }
                ? inner
                : exception;

        internal static string? NormalizeDiagnostic(string? diagnostic, string? exceptionMessage)
        {
            if (NormalizeUserFacingText(diagnostic) is not { Length: > 0 } normalizedDiagnostic)
                return null;

            var normalizedExceptionMessage = NormalizeUserFacingText(exceptionMessage);
            if (normalizedDiagnostic == normalizedExceptionMessage)
                return null;
            return normalizedDiagnostic == TargetInvocationDiagnostic
                   && !string.IsNullOrWhiteSpace(normalizedExceptionMessage)
                ? null
                : normalizedDiagnostic;
        }

        internal static string? NormalizeUserFacingText(string? value)
            => value is not { Length: > 0 } ? value : value.Replace('"', '\'');

        internal static string SimplifyTypeName(string typeName)
        {
            if (string.IsNullOrWhiteSpace(typeName))
                return string.Empty;

            var separator = Math.Max(typeName.LastIndexOf('.'), typeName.LastIndexOf('+'));
            return separator >= 0 && separator + 1 < typeName.Length
                ? typeName.Substring(separator + 1)
                : typeName;
        }

        internal static string? SimplifyStackTrace(string? stackTrace, bool keepSnippetLocations = false)
        {
            if (string.IsNullOrWhiteSpace(stackTrace))
                return null;

            try
            {
                using var reader = new StringReader(stackTrace);
                var frames = new List<string>();
                string? pendingSourceWrapper = null;
                bool reachedSnippet = false;
                while (reader.ReadLine() is { } line)
                {
                    var trimmed = line.Trim();
                    if (keepSnippetLocations && trimmed.Contains("ConduitGenerated.ExecuteCode.", StringComparison.Ordinal))
                    {
                        reachedSnippet = true;
                        var location = stackTraceFilePattern.Match(trimmed);
                        if (location.Success && location.Groups["line"].Value != "0")
                            frames.Add($"at {Path.GetFileName(location.Groups["file"].Value.Replace('\\', '/'))}:{location.Groups["line"].Value}");
                        continue;
                    }
                    if (trimmed.Length == 0
                        || reachedSnippet && (trimmed.Contains("System.Reflection.RuntimeMethodInfo.", StringComparison.Ordinal)
                            || trimmed.Contains("System.Reflection.MethodBase.Invoke", StringComparison.Ordinal))
                        || IsInternalStackTraceFrame(trimmed)
                        || IsAsyncMethodBuilderFrame(trimmed))
                        continue;

                    var frame = SimplifyStackTraceLine(trimmed);
                    if (pendingSourceWrapper is { } sourceWrapper)
                    {
                        pendingSourceWrapper = null;
                        if (!frame.IsStateMachine && frame.Identity == sourceWrapper)
                            continue;
                    }

                    frames.Add(frame.Text);
                    pendingSourceWrapper = frame.IsStateMachine ? frame.Identity : null;
                }

                return frames.Count == 0 ? null : string.Join("\n", ShortenFrames(frames));
            }
            catch
            {
                return stackTrace;
            }
        }

        static List<string> ShortenFrames(List<string> frames)
        {
            var shortened = new List<string>(frames.Count);
            for (var index = 0; index < frames.Count;)
            {
                var (length, repeats) = FindCycle(index);
                shortened.AddRange(frames.GetRange(index, length));
                if (repeats > 1)
                    shortened.Add(length == 1 ? $"… repeated {repeats} times" : $"… {length} frames repeated {repeats} times");
                index += length * repeats;
            }

            var omitted = shortened.Count - LeadingFrameLimit - TrailingFrameLimit;
            if (omitted > 1)
            {
                shortened.RemoveRange(LeadingFrameLimit, omitted);
                shortened.Insert(LeadingFrameLimit, $"… {omitted} frames omitted …");
            }

            return shortened;

            (int Length, int Repeats) FindCycle(int start)
            {
                for (var length = 1; length <= MaxCycleLength; length++)
                {
                    var end = start + length;
                    while (end < frames.Count && frames[end] == frames[end - length])
                        end++;
                    if ((end - start) / length is >= MinCollapsedRepeats and var repeats)
                        return (length, repeats);
                }

                return (1, 1);
            }
        }

        internal static string? TrimCommonLogTail(string? stackTrace)
        {
            if (string.IsNullOrWhiteSpace(stackTrace))
                return stackTrace;

            var end = stackTrace!.Length;
            var removedAny = false;
            while (true)
            {
                while (end > 0 && stackTrace[end - 1] is '\r' or '\n')
                    end--;
                if (end == 0)
                    return null;

                var lastLineBreak = stackTrace.LastIndexOf('\n', end - 1);
                var lineStart = lastLineBreak < 0 ? 0 : lastLineBreak + 1;
                var frame = stackTrace.Substring(lineStart, end - lineStart).TrimEnd();
                if (!IsCommonLogTailFrame(frame))
                    break;

                removedAny = true;
                end = lineStart == 0 ? 0 : lineStart - 1;
            }

            if (!removedAny)
                return stackTrace;

            var trimmed = stackTrace.Substring(0, end).TrimEnd('\r', '\n');
            return trimmed.Length == 0 ? null : trimmed;
        }

        static bool IsInternalStackTraceFrame(string line)
            => line.Contains("Conduit.", StringComparison.Ordinal)
               || line.Contains("ConduitGenerated.", StringComparison.Ordinal);

        static bool IsAsyncMethodBuilderFrame(string line)
        {
            var frame = line.StartsWith("at ", StringComparison.Ordinal) ? line.Substring(3) : line;
            return frame.StartsWith("System.Runtime.CompilerServices.AsyncVoidMethodBuilder", StringComparison.Ordinal)
                   || frame.StartsWith("System.Runtime.CompilerServices.AsyncTaskMethodBuilder", StringComparison.Ordinal)
                   || frame.StartsWith("System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder", StringComparison.Ordinal);
        }

        static bool IsCommonLogTailFrame(string frame)
            => frame is "System.Reflection.MethodBase:Invoke"
                or "UnityEngine.UnitySynchronizationContext:ExecuteTasks"
                or "NUnit.Framework.Internal.MethodWrapper:Invoke"
                or "NUnit.Framework.Internal.Commands.TestMethodCommand:RunNonAsyncTestMethod"
                or "NUnit.Framework.Internal.Commands.TestMethodCommand:RunTestMethod"
                or "NUnit.Framework.Internal.Commands.TestMethodCommand:Execute"
                or "UnityEditor.EditorApplication:Internal_CallUpdateFunctions"
                || frame.StartsWith("UnityEditor.TestTools.TestRunner.TestRun.", StringComparison.Ordinal)
                || frame.StartsWith("System.Runtime.CompilerServices.AsyncTaskMethodBuilder", StringComparison.Ordinal)
                && frame.EndsWith(":SetResult", StringComparison.Ordinal)
                || frame.StartsWith("System.Threading.Tasks.TaskCompletionSource", StringComparison.Ordinal)
                && frame.EndsWith(":TrySetResult", StringComparison.Ordinal)
                || frame.StartsWith(
                    "UnityEditor.Scripting.ScriptCompilation.EditorCompilationInterface:IsCompiling",
                    StringComparison.Ordinal
                );

        static (string Text, string Identity, bool IsStateMachine) SimplifyStackTraceLine(string line)
        {
            var match = stackTraceFilePattern.Match(line);
            var frame = match.Success
                ? line.Substring(0, match.Index).TrimEnd()
                : runtimeLocationPattern.Replace(line, string.Empty).TrimEnd();
            var simplified = SimplifyGeneratedMethodFrame(RemoveMethodParameters(frame));
            var path = match.Groups["file"].Value;
            // engine frames point at Unity's build machine, where nobody can open the file.
            if (!match.Success || path.Contains("/build/output/unity/", StringComparison.Ordinal))
                return (simplified.Text, simplified.Text, simplified.IsStateMachine);

            var fileName = Path.GetFileName(path.Replace('/', Path.DirectorySeparatorChar));
            return ($"{simplified.Text} ({fileName}:{match.Groups["line"].Value})", simplified.Text, simplified.IsStateMachine);
        }

        static (string Text, bool IsStateMachine) SimplifyGeneratedMethodFrame(string frame)
        {
            var stateMachineMatch = stateMachineFramePattern.Match(frame);
            if (stateMachineMatch.Success
                && SimplifyStateMachineMethodName(stateMachineMatch.Groups["method"].Value) is { } methodName)
                return (stateMachineMatch.Groups["type"].Value + ':' + methodName, true);

            var separator = frame.LastIndexOf(':');
            return separator >= 0
                   && SimplifyLocalFunctionName(frame.Substring(separator + 1)) is { } localFunctionName
                ? (frame.Substring(0, separator + 1) + localFunctionName, false)
                : (frame, false);
        }

        static string? SimplifyStateMachineMethodName(string generatedName)
            => SimplifyLocalFunctionName(generatedName)
               ?? (generatedName.Length > 0
                   && generatedName.IndexOf('<') < 0
                   && generatedName.IndexOf('>') < 0
                    ? generatedName
                    : null);

        static string? SimplifyLocalFunctionName(string generatedName)
        {
            var match = localFunctionNamePattern.Match(generatedName);
            return match.Success
                ? match.Groups["outer"].Value + '.' + match.Groups["local"].Value
                : null;
        }

        static string RemoveMethodParameters(string line)
        {
            var close = line.LastIndexOf(')');
            if (close < 0)
                return line;
            var open = line.LastIndexOf('(', close);
            return open < 0 ? line : line.Remove(open, close - open + 1).TrimEnd();
        }
    }
}
