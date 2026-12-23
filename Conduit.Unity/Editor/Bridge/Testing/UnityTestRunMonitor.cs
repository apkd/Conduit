#nullable enable

using System;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace Conduit
{
    sealed partial class UnityTestRunMonitor
    {
        // the player sends no heartbeat while a test blocks its main thread. a lost connection is noticed much earlier.
        const int PlayerHeartbeatTimeoutSeconds = 30 * 60;
        readonly ToolLogCapture logCapture;
        readonly Func<BridgeCommandResult, Task> complete;
        readonly Action<BridgeCommandResult> checkpointCompletion;
        readonly TestRunCallbacks callbacks;
        TestRunnerApi? testRunnerApi;
        PendingOperationState? run;
        BridgeCommandResult? pendingResult;
        bool callbacksRegistered;
        bool completionHooksInstalled;
        bool pendingCompletionRestored;
        int[] unrelatedPlayers = Array.Empty<int>();
        bool playerReported;
        double playerGoneAt;

        internal UnityTestRunMonitor(
            ToolLogCapture logCapture,
            Func<BridgeCommandResult, Task> complete,
            Action<BridgeCommandResult> checkpointCompletion
        )
        {
            this.logCapture = logCapture;
            this.complete = complete;
            this.checkpointCompletion = checkpointCompletion;
            callbacks = new(this);
        }

        internal void EnsureCallbacksRegistered()
        {
            if (callbacksRegistered)
                return;

            callbacksRegistered = true;
            GetOrCreateTestRunnerApi().RegisterCallbacks(callbacks);
        }

        internal void Start(PendingOperationState operation)
        {
            if (TryCompleteDirtySceneBlock(operation.CommandType)
                || TryCompleteBusyStartBlock(operation.CommandType)
                || TryCompleteCompileErrorStartBlock(operation.CommandType))
                return;

            var mode = operation.Kind == BridgeCommandKind.RunTestsEditMode ? TestMode.EditMode : TestMode.PlayMode;
            var playerRun = operation.Kind == BridgeCommandKind.RunTestsPlayer;
            var filter = new Filter { testMode = mode };
            RunTestsTool.ApplyFilter(filter, operation.TestFilter);
            if (playerRun)
                filter.targetPlatform = EditorUserBuildSettings.activeBuildTarget;

            if (mode == TestMode.PlayMode && !playerRun)
                ConduitGameView.PrepareForPlayMode();

            var settings = new ExecutionSettings(filter)
            {
                playerHeartbeatTimeout = PlayerHeartbeatTimeoutSeconds,
                overloadTestRunSettings = playerRun
                    ? new PlayerTestRunSettings(
                        EditorUserBuildSettings.activeBuildTarget == BuildTarget.StandaloneLinux64
                    )
                    : null,
            };
            // player runs leave the preferences alone
            if (!playerRun)
                EditorThrottle.BeforeTestRun();
            unrelatedPlayers = playerRun ? GetConnectedPlayers() : Array.Empty<int>();
            playerReported = false; // runs that someone else started report here, too
            playerGoneAt = 0;
            operation.TestRunGuid = GetOrCreateTestRunnerApi().Execute(settings);
            OperationPersistence.SaveActiveOperation(operation, operation.Kind);
            Observe(operation);
        }

        internal void Observe(PendingOperationState operation, BridgeCommandResult? restoredResult = null)
        {
            run = operation;
            pendingResult = restoredResult;
            pendingCompletionRestored = restoredResult != null;
            InstallCompletionHooks();
            if (restoredResult != null)
                TryCompletePendingRun();
        }

        internal void Stop()
        {
            RemoveCompletionHooks();
            run = null;
            pendingResult = null;
            pendingCompletionRestored = false;
            unrelatedPlayers = Array.Empty<int>();
            playerReported = false;
            playerGoneAt = 0;
        }

        internal bool Cancel()
        {
            if (run?.TestRunGuid is not { Length: > 0 } guid || !CancelRun(guid))
                return false;

            QueueCompletion(
                RunTestsTool.CreateRequestCancelledResult(),
                discardLogs: true
            );
            return true;
        }

        TestRunnerApi GetOrCreateTestRunnerApi()
            => testRunnerApi != null ? testRunnerApi : testRunnerApi = ScriptableObject.CreateInstance<TestRunnerApi>();
    }
}
