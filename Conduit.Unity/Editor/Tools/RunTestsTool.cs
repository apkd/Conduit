#nullable enable

using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor.TestTools.TestRunner.Api;

namespace Conduit
{
    static class RunTestsTool
    {
        const string UserStoppedPlayModeTestRunSignal = "Playmode tests were aborted because the player was stopped.";
        internal const int FullLogTestLimit = 3;
        internal static readonly string LargeTestRunLogNote =
            $"*Non-error logs are omitted when more than {FullLogTestLimit} tests run.*";
        static readonly HashSet<string> startedTestSet = new(StringComparer.Ordinal);
        static readonly List<string> listedTests = new();

        internal static void ApplyFilter(Filter filter, string? rawTestFilter)
        {
            ResetState();
            if (TestNameFilter.Normalize(rawTestFilter) is { Length: > 0 } activeTestFilterPattern)
                filter.groupNames = new[] { TestNameFilter.ToRegexPattern(activeTestFilterPattern) };
        }

        internal static bool ShouldBlockTestRun(bool isCompiling, bool isUpdating, bool isPlayingOrWillChangePlaymode)
            => isCompiling || isUpdating || isPlayingOrWillChangePlaymode;

        internal static bool ShouldFailTestRunForCompileErrors(bool scriptCompilationFailed)
            => scriptCompilationFailed;

        internal static string BuildBlockedTestRunDiagnostic(
            string commandType,
            bool isCompiling,
            bool isUpdating,
            bool isPlayingOrWillChangePlaymode)
        {
            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            builder.Append("Cannot start '");
            builder.Append(string.IsNullOrWhiteSpace(commandType) ? "run_tests" : commandType);
            builder.Append("' while Unity is busy:");

            var appendedReason = false;
            AppendReason("compiling scripts", isCompiling);
            AppendReason("updating assets", isUpdating);
            AppendReason("changing play mode", isPlayingOrWillChangePlaymode);
            builder.Append('.');
            return builder.ToString();

            void AppendReason(string reason, bool shouldAppend)
            {
                if (!shouldAppend)
                    return;

                builder.Append(appendedReason ? ", " : " ");
                builder.Append(reason);
                appendedReason = true;
            }
        }

        internal static string BuildCompileErrorTestRunDiagnostic(string commandType)
            => "The project has compilation errors.";

        internal static bool TryCreateUserStoppedPlayModeTestRunResult(
            string message,
            bool isPlayModeTestCommand,
            out BridgeCommandResult? result)
        {
            if (!IsUserStoppedPlayModeTestRun(message, isPlayModeTestCommand))
            {
                result = null;
                return false;
            }

            result = new()
            {
                outcome = ToolOutcome.Cancelled,
                diagnostic = "The user has manually stopped the play mode test run.",
            };
            return true;
        }

        internal static bool IsCancelledTestResult(ITestResultAdaptor result)
            => IsCancelledResultState(result.ResultState);

        internal static bool IsCancelledResultState(string? resultState)
            => resultState?.EndsWith("Cancelled", StringComparison.OrdinalIgnoreCase) == true;

        internal static BridgeCommandResult CreateCancelledTestRunResult(ITestResultAdaptor result)
            => new()
            {
                outcome = ToolOutcome.Cancelled,
                diagnostic = BuildCancelledTestRunDiagnostic(result),
            };

        internal static BridgeCommandResult CreateRequestCancelledResult()
            => new()
            {
                outcome = ToolOutcome.Cancelled,
                diagnostic = "The Unity test run was cancelled because its MCP request ended.",
            };

        internal static string BuildFailureSummary(ITestResultAdaptor result)
        {
            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            AppendFailures(result, builder);
            return builder.Trim().ToString();
        }

        internal static string BuildCompletionSummary(ITestResultAdaptor result)
        {
            var skipCount = result.SkipCount > 0
                ? result.SkipCount
                : result.TestStatus == TestStatus.Skipped ? 1 : 0;
            var summary = BuildCompletionCategorySummary(
                result.PassCount,
                result.FailCount,
                skipCount,
                result.InconclusiveCount,
                TryFindSkippedMessage(result)
            );
            if (result.FailCount <= 0
                || BuildFailureSummary(result) is not { Length: > 0 } failureSummary)
                return summary;

            return $"{summary}\n\n{failureSummary}";
        }

        internal static string BuildCompletionCategorySummary(
            int passCount,
            int failCount,
            int skipCount,
            int inconclusiveCount,
            string? skippedMessage)
        {
            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            AppendCategory("Passed", passCount);
            AppendCategory("Failed", failCount);
            AppendCategory("Skipped", skipCount);
            AppendCategory("Inconclusive", inconclusiveCount);
            if (builder.Length == 0)
                return "No tests ran.";

            if (skipCount > 0 && !string.IsNullOrWhiteSpace(skippedMessage))
                builder.Append("\n\n").Append(skippedMessage);

            return builder.ToString();

            void AppendCategory(string label, int count)
            {
                if (count <= 0)
                    return;

                if (builder.Length > 0)
                    builder.Append(' ');
                builder.Append(label);
                builder.Append(' ');
                builder.Append(count);
                builder.Append(" tests.");
            }
        }

        internal static void RecordStartedTest(ITestAdaptor test, bool includeNames)
        {
            if (test.IsSuite || test.HasChildren)
                return;

            var label = GetTestLabel(test);
            if (!string.IsNullOrWhiteSpace(label) && startedTestSet.Add(label) && includeNames)
                listedTests.Add(label);
        }

        internal static bool ShouldIncludeAllTestLogs()
            => ShouldIncludeAllTestLogs(startedTestSet.Count);

        internal static bool ShouldIncludeAllTestLogs(int testCount)
            => testCount <= FullLogTestLimit;

        internal static string FormatRunDiagnostic(string diagnostic, PendingOperationState run)
            => FormatRunDiagnostic(diagnostic, run.TestFilter, run.IncludeTestNames ? listedTests : null);

        internal static string FormatRunDiagnostic(string diagnostic, string? filter, IReadOnlyList<string>? names)
        {
            if (TestNameFilter.Normalize(filter) is { Length: > 0 } pattern)
                diagnostic += $"\nFilter: {pattern}";
            if (names == null)
                return diagnostic;

            var cases = names.Count == 0 ? "(none)" : string.Join("\n", names);
            return $"{diagnostic}\n\nRAN TESTS:\n{cases}";
        }

        internal static string BuildTestNameRegexPattern(string testFilter)
            => TestNameFilter.ToRegexPattern(testFilter);

        internal static void ResetState()
        {
            startedTestSet.Clear();
            listedTests.Clear();
        }

        static bool IsUserStoppedPlayModeTestRun(string message, bool isPlayModeTestCommand)
            => isPlayModeTestCommand
               && message is { Length: > 0 }
               && message.IndexOf(UserStoppedPlayModeTestRunSignal, StringComparison.Ordinal) >= 0;

        static string BuildCancelledTestRunDiagnostic(ITestResultAdaptor result)
        {
            var message = string.IsNullOrWhiteSpace(result.Message)
                ? "The Unity test run was cancelled before it reported run completion."
                : result.Message.Trim();
            var testLabel = string.IsNullOrWhiteSpace(result.FullName) ? result.Name : result.FullName;
            if (string.IsNullOrWhiteSpace(testLabel))
                return message;

            return $"{message}\n\nCANCELLED TEST:\n{testLabel}";
        }

        static bool AppendFailures(ITestResultAdaptor result, StringBuilder builder)
        {
            var appendedChildFailure = false;
            if (result.Children != null)
            {
                foreach (var child in result.Children)
                    appendedChildFailure |= AppendFailures(child, builder);
            }

            if (appendedChildFailure)
                return true;

            if (result.FailCount <= 0 || result.Message is not { Length: > 0 })
                return false;

            builder.Append(string.IsNullOrWhiteSpace(result.FullName) ? result.Name : result.FullName)
                .Append(": ")
                .AppendLine(result.Message);
            if (result.StackTrace is { Length: > 0 })
                builder.AppendLine(result.StackTrace);

            return true;
        }

        static string? TryFindSkippedMessage(ITestResultAdaptor result)
        {
            if (result.Children != null)
                foreach (var child in result.Children)
                    if (TryFindSkippedMessage(child) is { Length: > 0 } childMessage)
                        return childMessage;

            return result.TestStatus == TestStatus.Skipped && !string.IsNullOrWhiteSpace(result.Message)
                ? result.Message
                : null;
        }

        static string GetTestLabel(ITestAdaptor test)
            => string.IsNullOrWhiteSpace(test.FullName) ? test.Name : test.FullName;

    }
}
