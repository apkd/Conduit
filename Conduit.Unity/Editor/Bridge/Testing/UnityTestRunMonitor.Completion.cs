#nullable enable

using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Networking.PlayerConnection;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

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

        void HandleRunFinished(ITestResultAdaptor reported)
        {
            if (run == null || GetOwnResult(reported) is not { } result)
                return;

            logCapture.RemoveForeignTests(result);
            if (TestNameFilter.Normalize(run?.TestFilter) is { } filter
                && result.PassCount == 0 && result.FailCount == 0 && result.InconclusiveCount == 0
                && result.SkipCount == 0 && result.TestStatus != TestStatus.Skipped)
            {
                QueueCompletion(new() { outcome = ToolOutcome.NoTestsMatched, diagnostic = $"No tests matched `{filter}`." });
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
            playerReported = true;
            if (run == null || !MatchesRunMode(test))
                return;

            logCapture.HandleTestStarted(test);
            RunTestsTool.RecordStartedTest(test);
        }

        void HandleTestFinished(ITestResultAdaptor result)
        {
            if (run == null || !MatchesRunMode(result.Test))
                return;

            var cancelledCompletion = RunTestsTool.IsCancelledTestResult(result) && !IsAnotherRunActive()
                ? RunTestsTool.CreateCancelledTestRunResult(result)
                : null;

            logCapture.HandleTestFinished(result);

            // unity may stop a play mode run after the final Failed:Cancelled test without RunFinished
            if (cancelledCompletion != null)
                QueueCompletion(cancelledCompletion, discardLogs: true);
        }

        void HandleRunError(string message)
        {
            // Unity doesn't say which run failed. a failed run also disappears, which is noticed on its own.
            if (IsAnotherRunActive())
                return;

            if (run?.TestRunGuid is { Length: > 0 } guid)
                CancelRun(guid);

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
            try
            {
                ObserveRun();
            }
            catch (Exception exception)
            {
                _ = complete(BridgeCommandResult.FromException(exception));
            }
        }

        void ObserveRun()
        {
            if (pendingResult != null)
            {
                TryCompletePendingRun();
                return;
            }

            if (run?.Kind == BridgeCommandKind.RunTestsPlayer && HasTestPlayerExited())
            {
                CancelRun(run.TestRunGuid!);
                QueueCompletion(new() { outcome = ToolOutcome.Exception, diagnostic = DescribePlayerExit() });
                return;
            }

            // entering Play Mode can briefly hide the job
            var playMode = run?.Kind == BridgeCommandKind.RunTestsPlayMode;
            if (run != null && !(playMode && EditorApplication.isPlaying) && GetOwnedRunActivity() == false)
                // unity drops a cancelled job without a RunFinished callback
                QueueCompletion(new()
                {
                    outcome = ToolOutcome.Cancelled,
                    diagnostic = $"Unity stopped `{run.CommandType}` without reporting a result. "
                                 + "This happens when the run or a prompt to save scenes is cancelled in the Editor.",
                });
        }

        static bool CanCompleteDespiteStuckTestRunner(BridgeCommandResult result)
            => result.outcome is ToolOutcome.Cancelled or ToolOutcome.Exception;

        static int[] GetConnectedPlayers()
            => EditorConnection.instance.ConnectedPlayers.Select(player => player.playerId).ToArray();

        // the Test Framework only notices a missing player when its heartbeat has been absent for ten minutes
        bool HasTestPlayerExited()
        {
            const double graceSeconds = 5; // the last results can still be on their way
            if (!playerReported || GetConnectedPlayers().Except(unrelatedPlayers).Any())
            {
                playerGoneAt = 0;
                return false;
            }

            var now = EditorApplication.timeSinceStartup;
            if (playerGoneAt == 0)
                playerGoneAt = now;
            return now - playerGoneAt >= graceSeconds;
        }

        static string DescribePlayerExit()
        {
            var started = RunTestsTool.StartedTests;
            var diagnostic = "The test player exited or crashed before it reported its results.";
            if (started.Count > 0)
                diagnostic += $"\n{started.Count} tests had started. The last one was {started[^1]}.";
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var logRoot = Application.platform == RuntimePlatform.WindowsEditor
                ? Path.Combine(home, "AppData", "LocalLow") : Path.Combine(home, ".config", "unity3d");
            var log = Path.Combine(logRoot, Application.companyName, Application.productName, "Player.log");
            return File.Exists(log) ? $"{diagnostic}\nPlayer log: {log}" : diagnostic;
        }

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
            var activeTestMode = IsAnotherRunActive() ? GetActiveTestRunMode() ?? "other" : null;
            if (RunTestsTool.BuildBlockedTestRunDiagnostic(commandType, EditorActivity.Current, activeTestMode) is not { } diagnostic)
                return false;

            _ = complete(BridgeCommandResult.Error(diagnostic));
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
            EditorPump.Update += OnCompletionUpdate;
        }

        void RemoveCompletionHooks()
        {
            if (!completionHooksInstalled)
                return;

            completionHooksInstalled = false;
            EditorPump.Update -= OnCompletionUpdate;
        }
    }
}
