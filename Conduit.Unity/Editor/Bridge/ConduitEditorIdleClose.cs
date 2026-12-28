#nullable enable

using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class ConduitEditorIdleClose
    {
        const string UserProtectedKey = "Conduit.IdleClose.UserProtected";
        const string LastUserInputKey = "Conduit.LastUserInput";
        const double MemoryWantedMinutes = 5;
        static readonly string projectPath = Path.GetDirectoryName(Application.dataPath)!;
        static readonly FileInfo activity = ActivityFile(projectPath);
        static readonly EditorIdleCloseState state = new(
            SessionState.GetBool(UserProtectedKey, true) ? EditorIdleOwnership.User : EditorIdleOwnership.Agent,
            EditorApplication.timeSinceStartup,
            () => ReadAgentIdleSeconds(activity),
            SessionState.GetFloat(LastUserInputKey, float.NegativeInfinity)
        );
        static IDisposable? inputSubscription;
        static bool initialized;
        static bool closing;
        static bool inputWarningShown;
        static double nextCheck;

        internal static void Initialize(EditorIdleOwnership launchOwnership)
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            try
            {
                if (!Application.isBatchMode)
                    activity.Directory!.Create(); // hooks can touch the file even before the first snippet
                BridgeIdleCloseMarker.Clear(projectPath);
            }
            catch (Exception exception)
            {
                ConduitDiagnostics.Warn($"Could not prepare idle-close markers: {exception.Message}");
            }

            if (Application.isBatchMode || initialized)
                return;

            initialized = true;
            try
            {
                inputSubscription = ConduitEditorInput.Subscribe(RecordUserInteraction);
            }
            catch (Exception exception)
            {
                ConduitDiagnostics.Warn($"Could not observe Editor input: {exception.Message}");
            }

            EditorApplication.focusChanged += OnFocusChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            EditorApplication.quitting += Dispose;
            AssemblyReloadEvents.beforeAssemblyReload += Dispose;
            if (launchOwnership == EditorIdleOwnership.Agent)
                RecordAgentInteraction();
        }

        internal static FileInfo ActivityFile(string project)
            => new(Path.Combine(project, "Library", "Conduit", "agent-activity"));

        internal static double? ReadAgentIdleSeconds(FileInfo marker)
        {
            try
            {
                marker.Refresh();
                return marker.Exists ? (DateTime.UtcNow - marker.LastWriteTimeUtc).TotalSeconds : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return null;
            }
        }

        internal static void RecordCommand(BridgeMessage message)
        {
            if (!initialized || message.command is not { } command)
                return;

            // compilation setup is agent work; automatic status probes are not user requests
            if (command.command_type != BridgeCommandTypes.Status || command.track_usage)
                RecordAgentInteraction();
        }

        static void RecordAgentInteraction()
        {
            if (state.Ownership == EditorIdleOwnership.User)
                SessionState.SetBool(UserProtectedKey, false);
            state.RecordAgentInteraction(EditorApplication.timeSinceStartup);
        }

        static void RecordUserInteraction()
        {
            if (state.Ownership == EditorIdleOwnership.Agent)
            {
                SessionState.SetBool(UserProtectedKey, true);
                nextCheck = 0; // switch back to the monitor rate on the next update
            }
            state.RecordUserInteraction(EditorApplication.timeSinceStartup);
        }

        internal static void Update()
        {
            double now = EditorApplication.timeSinceStartup;
            if (!initialized || closing || now < nextCheck)
                return;

            nextCheck = now + 1d;
            EditorThrottle.Update(state, now, inputSubscription != null);
            OpenSceneRecorder.Update();
            if (ShouldClose(now))
                TryClose();
        }

        static bool ShouldClose(double now)
        {
            var settings = ConduitSettings.instance;
            // disabled or user-owned sessions need no busy-state probes
            if (!settings.AutomaticallyCloseWhenIdle || state.Ownership == EditorIdleOwnership.User)
            {
                state.Postpone(now);
                return false;
            }

            if (inputSubscription == null && !inputWarningShown)
            {
                inputWarningShown = true;
                ConduitDiagnostics.Warn("Automatic idle closing is suspended because this Unity version's Editor input hook is unavailable.");
            }

            return state.ShouldClose(
                now,
                LimitIdleMinutes(projectPath, settings.IdleCloseMinutes),
                inputSubscription == null || IsBlocked() ? EditorIdleAvailability.Busy : EditorIdleAvailability.Idle
            );
        }

        /// <summary>Shortens the idle limit while an agent waits for memory. An external hook touches the marker again and again meanwhile.</summary>
        internal static double LimitIdleMinutes(string project, double minutes)
            => File.GetLastWriteTimeUtc(Path.Combine(project, "Library", "Conduit", "memory-wanted")) > DateTime.UtcNow.AddMinutes(-1)
                ? Math.Min(minutes, MemoryWantedMinutes)
                : minutes;

        static bool IsBlocked()
            => EditorApplication.isFocused
               || EditorApplication.isPlayingOrWillChangePlaymode
               || EditorApplication.isCompiling
               || EditorApplication.isUpdating
               || BuildPipeline.isBuildingPlayer
               || ConduitConnection.HasIncomingMessages
               || ConduitToolRunner.HasOutstandingWork
               || ConduitToolRunner.IsTestRunnerActive();

        static void TryClose()
        {
            closing = true; // save callbacks must not start another close attempt
            try
            {
                if (ConduitEditorSaveUtility.TrySave())
                {
                    // saving can run callbacks or accept another command before shutdown commits
                    if (!ShouldClose(EditorApplication.timeSinceStartup))
                        return;

                    OpenSceneRecorder.Update(); // saving gives untitled scenes a path
                    BridgeIdleCloseMarker.Write(projectPath);
                    ConduitDiagnostics.Info("Closing Unity after a long idle period. Changes have been saved.");
                    EditorApplication.Exit(0);
                }
            }
            catch (Exception exception)
            {
                try
                {
                    BridgeIdleCloseMarker.Clear(projectPath);
                }
                catch (Exception cleanupException)
                {
                    ConduitDiagnostics.Warn($"Could not remove the idle-close marker: {cleanupException.Message}");
                }
                ConduitDiagnostics.Error("Could not close Unity after an idle period. The Editor will remain open.", exception);
            }
            finally
            {
                closing = false;
            }

            // back off after a failed save or exit, without overwriting activity noticed during the save.
            state.Postpone(EditorApplication.timeSinceStartup);
        }

        static void OnFocusChanged(bool focused)
        {
            state.Postpone(EditorApplication.timeSinceStartup);
            EditorThrottle.Invalidate();
        }

        static void OnPlayModeStateChanged(PlayModeStateChange change)
        {
            // unity reloads the General preferences on both sides of play mode
            EditorThrottle.Invalidate();
            if (change == PlayModeStateChange.ExitingEditMode)
                OpenSceneRecorder.Update();
        }

        static void Dispose()
        {
            initialized = false;
            if (state.LastUserInput >= 0)
                SessionState.SetFloat(LastUserInputKey, (float)state.LastUserInput);
            EditorThrottle.Restore();
            inputSubscription?.Dispose();
            inputSubscription = null;
            EditorApplication.focusChanged -= OnFocusChanged;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.quitting -= Dispose;
            AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
        }
    }
}
