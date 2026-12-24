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
        // Mono's exceptions end frames with "[0x00012] in File.cs:12", while Unity's log callback writes "(at File.cs:12)".
        // code without a source file has "[0x00012] in <hash>:0" or "<0x4032c240 + 0x00004> in <hash>:0".
        // CoreCLR writes " in File.cs:line 12" in both places.
        static readonly Regex stackTraceFilePattern = new(
            @"\s*(?:(?:\[0x[0-9a-fA-F]+\]|<0x[0-9a-fA-F]+ \+ 0x[0-9a-fA-F]+>|(?<=\)))\s+in\s+(?<file>.+?)(?::line\s+|:)(?<line>\d+)|\(at\s+(?<file>.+):(?<line>\d+)\))\s*$",
            RegexOptions.Compiled
        );
        static readonly Regex runtimeLocationPattern = new(@"\s*\(<[^>]+>:\d+\)\s*$", RegexOptions.Compiled);
        // "Type/<Method>d__1:MoveNext" in Mono and "Namespace.<Method>d__1.MoveNext" in CoreCLR, whose logs leave out the outer type.
        static readonly Regex stateMachineFramePattern = new(
            @"^(?:(?<type>.+)[/+.])?<(?<method>.+)>d(?:__\d+)?(?<separator>[:.])MoveNext$",
            RegexOptions.Compiled
        );
        static readonly Regex localFunctionNamePattern = new(@"^<(?<outer>[^>]+)>g__(?<local>[^|]+)\|[\d_]+$", RegexOptions.Compiled);

        internal static BridgeExceptionInfo ToInfo(Exception exception)
        {
            var effective = UnwrapTargetInvocationException(exception);
            return new()
            {
                type = SimplifyTypeName(effective.GetType().FullName ?? effective.GetType().Name),
                message = effective.Message ?? string.Empty,
                stack_trace = SimplifyStackTrace(effective.StackTrace, keepSnippetLocations: true),
            };
        }

        internal static Exception UnwrapTargetInvocationException(Exception exception)
            => exception is TargetInvocationException { InnerException: { } inner }
                ? inner
                : exception;

        internal static string? NormalizeDiagnostic(string? diagnostic, string? exceptionMessage)
        {
            if (string.IsNullOrEmpty(diagnostic) || diagnostic == exceptionMessage)
                return null;
            return diagnostic == TargetInvocationDiagnostic && !string.IsNullOrWhiteSpace(exceptionMessage)
                ? null
                : diagnostic;
        }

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
                StackFrame? stateMachine = null;
                bool reachedSnippet = false;
                while (reader.ReadLine() is { } line)
                {
                    var trimmed = line.Trim();
                    var location = stackTraceFilePattern.Match(trimmed);
                    var path = location.Groups["file"].Value.Replace('\\', '/');
                    var member = location.Success
                        ? trimmed.Substring(0, location.Index).TrimEnd()
                        : runtimeLocationPattern.Replace(trimmed, string.Empty).TrimEnd();
                    if (keepSnippetLocations && member.Contains("ConduitGenerated.ExecuteCode.", StringComparison.Ordinal))
                    {
                        reachedSnippet = true;
                        if (location.Success && location.Groups["line"].Value != "0")
                            frames.Add($"at {Path.GetFileName(path)}:{location.Groups["line"].Value}");
                        continue;
                    }
                    if (member.Length == 0
                        || reachedSnippet && IsReflectionFrame(member)
                        || IsInternalStackTraceFrame(member)
                        || IsAsyncMethodBuilderFrame(member))
                        continue;

                    var frame = StackFrame.Parse(RemoveMethodParameters(member));
                    // engine frames point at Unity's build machine, where nobody can open the file.
                    if (location.Success && !path.StartsWith("<", StringComparison.Ordinal) && !path.Contains("/build/output/unity/", StringComparison.Ordinal))
                        frame.Location = $" ({Path.GetFileName(path)}:{location.Groups["line"].Value})";

                    if (stateMachine is { } running && frame.Starts(running))
                    {
                        // the state machine knows the line, but the method that started it has the full name.
                        frame.Location = running.Location;
                        frames[frames.Count - 1] = frame.ToString();
                        stateMachine = null;
                        continue;
                    }

                    frames.Add(frame.ToString());
                    stateMachine = frame.IsStateMachine ? frame : null;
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

        static bool IsReflectionFrame(string line)
            => line.Contains("System.Reflection.RuntimeMethodInfo.", StringComparison.Ordinal)
               || line.Contains("System.Reflection.MethodBase.Invoke", StringComparison.Ordinal)
               || line.Contains("System.Reflection.MethodBaseInvoker.", StringComparison.Ordinal)
               || line.Contains("System.RuntimeMethodHandle.InvokeMethod", StringComparison.Ordinal)
               || line.Contains("InvokeStub_", StringComparison.Ordinal);

        static bool IsAsyncMethodBuilderFrame(string line)
        {
            var frame = line.StartsWith("at ", StringComparison.Ordinal) ? line.Substring(3) : line;
            return frame.StartsWith("System.Runtime.CompilerServices.AsyncVoidMethodBuilder", StringComparison.Ordinal)
                   || frame.StartsWith("System.Runtime.CompilerServices.AsyncMethodBuilderCore", StringComparison.Ordinal)
                   || frame.StartsWith("System.Runtime.CompilerServices.AsyncTaskMethodBuilder", StringComparison.Ordinal)
                   || frame.StartsWith("System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder", StringComparison.Ordinal);
        }

        static bool IsCommonLogTailFrame(string frame)
        {
            // Mono's logs write "Type:Method", CoreCLR's write "Type.Method".
            frame = frame.Replace(':', '.');
            return frame is "System.Reflection.MethodBase.Invoke"
                or "System.Reflection.RuntimeMethodInfo.Invoke"
                or "UnityEngine.UnitySynchronizationContext.ExecuteTasks"
                or "NUnit.Framework.Internal.MethodWrapper.Invoke"
                or "NUnit.Framework.Internal.Commands.TestMethodCommand.RunNonAsyncTestMethod"
                or "NUnit.Framework.Internal.Commands.TestMethodCommand.RunTestMethod"
                or "NUnit.Framework.Internal.Commands.TestMethodCommand.Execute"
                or "UnityEditor.EditorApplication.Internal_CallUpdateFunctions"
                || frame.StartsWith("UnityEditor.TestTools.TestRunner.TestRun.", StringComparison.Ordinal)
                || frame.StartsWith("System.Runtime.CompilerServices.AsyncTaskMethodBuilder", StringComparison.Ordinal)
                && frame.EndsWith(".SetResult", StringComparison.Ordinal)
                || frame.StartsWith("System.Threading.Tasks.TaskCompletionSource", StringComparison.Ordinal)
                && frame.EndsWith(".TrySetResult", StringComparison.Ordinal)
                || frame.StartsWith(
                    "UnityEditor.Scripting.ScriptCompilation.EditorCompilationInterface.IsCompiling",
                    StringComparison.Ordinal
                );
        }

        struct StackFrame
        {
            string type;
            string separator;
            string method;
            internal string? Location;
            internal bool IsStateMachine;

            internal static StackFrame Parse(string frame)
            {
                var match = stateMachineFramePattern.Match(frame);
                if (match.Success && SimplifyStateMachineMethodName(match.Groups["method"].Value) is { } startMethod)
                    return new()
                    {
                        type = match.Groups["type"].Value,
                        separator = match.Groups["type"].Success ? match.Groups["separator"].Value : string.Empty,
                        method = startMethod,
                        IsStateMachine = true,
                    };

                var separator = frame.LastIndexOfAny(new[] { ':', '.' });
                var name = frame.Substring(separator + 1);
                return new()
                {
                    type = frame.Substring(0, Math.Max(separator, 0)),
                    separator = separator < 0 ? string.Empty : frame.Substring(separator, 1),
                    method = SimplifyLocalFunctionName(name) ?? name,
                };
            }

            /// <summary>Whether this is the method that started a state machine. CoreCLR's logs only have the namespace of the latter, if any.</summary>
            internal readonly bool Starts(in StackFrame stateMachine)
                => !IsStateMachine
                   && method == stateMachine.method
                   && (type == stateMachine.type
                       || stateMachine.type.Length == 0
                       || stateMachine.separator == "." && type.StartsWith(stateMachine.type + '.', StringComparison.Ordinal));

            public readonly override string ToString() => type + separator + method + Location;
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
