#nullable enable

using System;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;

namespace Conduit
{
    sealed partial class UnityTestRunMonitor
    {
        internal static bool ShouldWaitForCompletion(
            bool isTestRunnerActive,
            bool isCompiling,
            bool isUpdating,
            bool isPlaying,
            bool isPlayingOrWillChangePlaymode,
            bool completeDespiteStuckTestRunner)
            => isCompiling
               || isUpdating
               || isPlaying
               || isPlayingOrWillChangePlaymode
               || isTestRunnerActive && !completeDespiteStuckTestRunner;

        void HandleRunFinished(ITestResultAdaptor result)
        {
            if (TestNameFilter.Normalize(run?.TestFilter) is { } filter
                && result.PassCount == 0 && result.FailCount == 0 && result.InconclusiveCount == 0
                && result.SkipCount == 0 && result.TestStatus != TestStatus.Skipped)
            {
                QueueCompletion(new() { outcome = ToolOutcome.NoTestsMatched, diagnostic = $"No tests matched '{filter}'." });
                return;
            }

            QueueCompletion(
                new()
                {
                    outcome = result.FailCount > 0 ? ToolOutcome.TestFailed : ToolOutcome.Success,
                    diagnostic = RunTestsTool.BuildCompletionSummary(result),
                }
            );
        }

        void HandleTestStarted(ITestAdaptor test)
        {
            if (run == null)
                return;

            logCapture.HandleTestStarted(test);
            RunTestsTool.RecordStartedTest(test, run.IncludeTestNames);
        }

        void HandleTestFinished(ITestResultAdaptor result)
        {
            if (run == null)
                return;

            var cancelledCompletion = RunTestsTool.IsCancelledTestResult(result)
                ? RunTestsTool.CreateCancelledTestRunResult(result)
                : null;

            logCapture.HandleTestFinished(result);

            // unity may stop a play mode run after the final Failed:Cancelled test without RunFinished
            if (cancelledCompletion != null)
                QueueCompletion(cancelledCompletion, discardLogs: true);
        }

        void HandleRunError(string message)
        {
            if (run?.TestRunGuid is { Length: > 0 } guid)
                TestRunnerApi.CancelTestRun(guid);

            if (RunTestsTool.TryCreateUserStoppedPlayModeTestRunResult(
                    message,
                    run?.Kind == BridgeCommandKind.RunTestsPlayMode,
                    out var stoppedResult
                ))
            {
                QueueCompletion(stoppedResult!, discardLogs: true);
                return;
            }

            QueueCompletion(
                new()
                {
                    outcome = ToolOutcome.Exception,
                    diagnostic = message,
                    exception = new()
                    {
                        type = typeof(InvalidOperationException).FullName ?? nameof(InvalidOperationException),
                        message = message,
                    },
                }
            );
        }

        void QueueCompletion(BridgeCommandResult result, bool discardLogs = false)
        {
            if (run == null)
                return;

            if (pendingResult != null && !ShouldReplacePendingResult(result))
                return;

            // cancellation and runner errors take precedence over a normal completion callback
            // callbacks can fire before play mode exits and before all log messages are delivered
            if (result.outcome != ToolOutcome.NoTestsMatched)
                result.diagnostic = RunTestsTool.FormatRunDiagnostic(result.diagnostic ?? string.Empty, run);
            pendingResult = result;
            pendingCompletionRestored = false;
            checkpointCompletion(result);
            if (discardLogs)
                logCapture.DiscardOnCompletion();

            InstallCompletionHooks();
            TryCompletePendingRun();
        }

        static bool ShouldReplacePendingResult(BridgeCommandResult result)
            => result.outcome is ToolOutcome.Exception or ToolOutcome.Cancelled;

        void TryCompletePendingRun()
        {
            if (pendingResult == null)
                return;

            var isTestRunnerActive = IsTestRunStillActive();
            var isCompiling = EditorApplication.isCompiling;
            var isUpdating = EditorApplication.isUpdating;
            var isPlaying = EditorApplication.isPlaying;
            var isPlayingOrWillChangePlaymode = EditorApplication.isPlayingOrWillChangePlaymode;
            if (ShouldWaitForCompletion(
                    isTestRunnerActive,
                    isCompiling,
                    isUpdating,
                    isPlaying,
                    isPlayingOrWillChangePlaymode,
                    pendingCompletionRestored || CanCompleteDespiteStuckTestRunner(pendingResult)
                ))
                return;

            var result = pendingResult;
            pendingResult = null;
            pendingCompletionRestored = false;
            RemoveCompletionHooks();
            _ = complete(result);
        }

        void OnCompletionUpdate()
        {
            if (pendingResult != null)
            {
                TryCompletePendingRun();
                return;
            }

            if (run?.Kind == BridgeCommandKind.RunTestsPlayMode && !EditorApplication.isPlaying)
            {
                // cancelling entry can remove the Unity test job without a single test or RunFinished callback
                if (GetOwnedRunActivity() == false)
                    QueueCompletion(new()
                    {
                        outcome = ToolOutcome.Cancelled,
                        diagnostic = "The Unity Play Mode test run ended without reporting a result.",
                    });
                return;
            }

            if (run is { IsAsync: true } && IsTestRunStillActive())
            {
                var mode = run.Kind == BridgeCommandKind.RunTestsEditMode ? TestMode.EditMode : TestMode.PlayMode;
                _ = complete(CreateAsyncStartedResult(mode));
            }
        }

        static bool CanCompleteDespiteStuckTestRunner(BridgeCommandResult result)
            => result.outcome is ToolOutcome.Cancelled or ToolOutcome.Exception;

        static BridgeCommandResult CreateAsyncStartedResult(TestMode mode)
            => new()
            {
                outcome = ToolOutcome.Success,
                return_value = $"{GetTestModeDisplayName(mode)} tests are running asynchronously. You can use other tools while the test run continues.",
            };

        static string GetTestModeDisplayName(TestMode mode)
            => mode == TestMode.EditMode ? "Edit mode" : "Play mode";

        bool TryCompleteDirtySceneBlock(string commandType)
        {
            if (ConduitSceneCommandUtility.BuildDirtySceneDiagnostic(commandType) is not { Length: > 0 } diagnostic)
                return false;

            _ = complete(
                new()
                {
                    outcome = ToolOutcome.DirtyScene,
                    diagnostic = diagnostic,
                }
            );
            return true;
        }

        bool TryCompleteBusyStartBlock(string commandType)
        {
            var isCompiling = EditorApplication.isCompiling;
            var isUpdating = EditorApplication.isUpdating;
            var isPlayingOrWillChangePlaymode = EditorApplication.isPlayingOrWillChangePlaymode;
            if (!RunTestsTool.ShouldBlockTestRun(isCompiling, isUpdating, isPlayingOrWillChangePlaymode))
                return false;

            _ = complete(
                new()
                {
                    outcome = ToolOutcome.Exception,
                    diagnostic = RunTestsTool.BuildBlockedTestRunDiagnostic(
                        commandType,
                        isCompiling,
                        isUpdating,
                        isPlayingOrWillChangePlaymode
                    ),
                }
            );
            return true;
        }

        bool TryCompleteCompileErrorStartBlock(string commandType)
        {
            if (!RunTestsTool.ShouldFailTestRunForCompileErrors(EditorUtility.scriptCompilationFailed))
                return false;

            _ = complete(
                new()
                {
                    outcome = ToolOutcome.CompileError,
                    diagnostic = RunTestsTool.BuildCompileErrorTestRunDiagnostic(commandType),
                }
            );
            return true;
        }

        void InstallCompletionHooks()
        {
            if (completionHooksInstalled)
                return;

            completionHooksInstalled = true;
            EditorApplication.update += OnCompletionUpdate;
        }

        void RemoveCompletionHooks()
        {
            if (!completionHooksInstalled)
                return;

            completionHooksInstalled = false;
            EditorApplication.update -= OnCompletionUpdate;
        }
    }
}
