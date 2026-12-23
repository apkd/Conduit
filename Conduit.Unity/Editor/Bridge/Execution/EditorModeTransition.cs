#nullable enable

using System;
using System.Threading.Tasks;
using UnityEditor;

namespace Conduit
{
    sealed class EditorModeTransition
    {
        // play mode flags can lag for a frame or two; a short grace period avoids false busy failures
        static readonly TimeSpan enterPlayModeBusyWaitTimeout = TimeSpan.FromSeconds(1);
        readonly Func<BridgeCommandResult, Task> complete;
        PendingOperationState? operation;
        double enterPlayModeBusyWaitDeadline;

        internal EditorModeTransition(Func<BridgeCommandResult, Task> complete)
            => this.complete = complete;

        internal void Start(PendingOperationState operation)
        {
            this.operation = operation;
            EditorPump.Update += OnUpdate;
            TryAdvance();
        }

        internal void Stop()
        {
            if (operation == null)
                return;
            EditorPump.Update -= OnUpdate;
            operation = null;
            enterPlayModeBusyWaitDeadline = 0;
        }

        internal static bool ShouldWaitToEnterPlayMode(bool isCompiling, bool isUpdating, bool changingMode)
            => isCompiling || isUpdating || changingMode;

        internal static bool ShouldFailEnterPlayForCompileErrors(bool scriptCompilationFailed)
            => scriptCompilationFailed;

        internal static string BuildEnterPlayBusyDiagnostic(bool isCompiling, bool isUpdating, bool changingMode)
        {
            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            builder.Append("Cannot enter play mode while Unity is busy:");

            var appendedReason = false;
            AppendReason("compiling scripts", isCompiling);
            AppendReason("updating assets", isUpdating);
            AppendReason("changing play mode", changingMode);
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

        internal static string BuildEnterPlayCompileErrorDiagnostic()
            => "Cannot enter play mode because the project has compilation errors.";

        internal static string BuildCompletionDiagnostic(bool targetPlayMode, bool changedMode, bool isPaused)
            => ((targetPlayMode, changedMode) switch
            {
                (true, true)   => $"Entered play mode. Paused: {(isPaused ? "yes" : "no")}.",
                (true, false)  => $"Already in play mode. Paused: {(isPaused ? "yes" : "no")}.",
                (false, true)  => "Entered edit mode.",
                (false, false) => "Already in edit mode.",
            }) + DetourEditorLifecycle.BuildCompletionSuffix(targetPlayMode);

        void OnUpdate()
        {
            try
            {
                TryAdvance();
            }
            catch (Exception exception)
            {
                _ = complete(BridgeCommandResult.FromException(exception));
            }
        }

        void TryAdvance()
        {
            if (operation is not { } current)
                return;

            bool targetPlayMode = current.Kind == BridgeCommandKind.PlayMode;
            bool playing = EditorApplication.isPlaying;
            bool willPlay = EditorApplication.isPlayingOrWillChangePlaymode;
            if (playing == targetPlayMode && willPlay == targetPlayMode)
            {
                _ = complete(BridgeCommandResult.Success(
                    BuildCompletionDiagnostic(targetPlayMode, current.ModeChangeRequested, EditorApplication.isPaused)));
                return;
            }

            if (current.ModeChangeRequested)
            {
                // a project callback can veto the change before the next editor update.
                if (willPlay != targetPlayMode)
                    _ = complete(new()
                    {
                        outcome = ToolOutcome.Cancelled,
                        diagnostic = $"Unity cancelled the transition to {(targetPlayMode ? "Play" : "Edit")} Mode. Check the Editor Console for the reason.",
                    });
                return;
            }

            bool needsRequest = willPlay != targetPlayMode;
            if (needsRequest && targetPlayMode && !PrepareToEnterPlayMode(playing != willPlay))
                return;

            // adopt a transition already headed to the target, or checkpoint before the setter can reload the domain.
            current.ModeChangeRequested = true;
            OperationPersistence.SaveActiveOperation(current, current.Kind);
            if (needsRequest)
                EditorApplication.isPlaying = targetPlayMode;
        }

        bool PrepareToEnterPlayMode(bool changingMode)
        {
            bool compiling = EditorApplication.isCompiling, updating = EditorApplication.isUpdating;
            if (ShouldWaitToEnterPlayMode(compiling, updating, changingMode))
            {
                var now = EditorApplication.timeSinceStartup;
                if (enterPlayModeBusyWaitDeadline == 0)
                    enterPlayModeBusyWaitDeadline = now + enterPlayModeBusyWaitTimeout.TotalSeconds;
                else if (now >= enterPlayModeBusyWaitDeadline)
                    _ = complete(BridgeCommandResult.Error(BuildEnterPlayBusyDiagnostic(compiling, updating, changingMode)));
                return false;
            }

            if (ShouldFailEnterPlayForCompileErrors(EditorUtility.scriptCompilationFailed))
            {
                _ = complete(
                    new()
                    {
                        outcome = ToolOutcome.CompileError,
                        diagnostic = BuildEnterPlayCompileErrorDiagnostic(),
                    }
                );
                return false;
            }

            ConduitGameView.PrepareForPlayMode();
            return true;
        }
    }
}
