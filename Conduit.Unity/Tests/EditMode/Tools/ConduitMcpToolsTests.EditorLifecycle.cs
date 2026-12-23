#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NUnit.Framework;
using Conduit;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

public sealed partial class ConduitMcpToolsTests
{
    [Test]
    public void ClientWorkSnapshot_TracksOutstandingActiveAndQueuedOperations()
    {
        var activeOperation = new PendingOperationState
        {
            CommandType = BridgeCommandTypes.ExecuteCode,
            ClientID = 17,
        };
        var queuedOperation = new PendingOperationState
        {
            CommandType = BridgeCommandTypes.Show,
            ClientID = 23,
        };

        var schedule = new EditorCommandSchedule();
        activeOperation.IsAcknowledged = true;
        schedule.Enqueue(activeOperation);
        schedule.StartNext();
        schedule.Enqueue(queuedOperation);
        var snapshot = new ClientWorkSnapshot(schedule, 0);

        Assert.That(snapshot.ActiveCommandType, Is.EqualTo(BridgeCommandTypes.ExecuteCode));
        Assert.That(snapshot.HasOutstandingClientWork(17), Is.True);
        Assert.That(snapshot.HasOutstandingClientWork(23), Is.True);
        Assert.That(snapshot.HasOutstandingClientWork(0), Is.False);
        Assert.That(snapshot.HasOutstandingClientWork(99), Is.False);
    }

    [Test]
    public void ClientWorkSnapshot_TracksReconnectableDisconnectedOperationsAndPendingResults()
    {
        var schedule = new EditorCommandSchedule();
        Assert.That(new ClientWorkSnapshot(schedule, DateTime.MaxValue.Ticks).HasReconnectableWorkForAnyClient(), Is.True);
        Assert.That(new ClientWorkSnapshot(schedule, DateTime.UtcNow.AddSeconds(-1).Ticks).HasReconnectableWorkForAnyClient(), Is.False);
        schedule.Enqueue(new() { ClientID = 0, IsAcknowledged = true });
        Assert.That(new ClientWorkSnapshot(schedule, 0).HasReconnectableWorkForAnyClient(), Is.True);
        schedule.StartNext();
        Assert.That(new ClientWorkSnapshot(schedule, 0).HasReconnectableWorkForAnyClient(), Is.True);
    }

    [Test]
    public void UnfocusedGameView_CoverTabSelectionPrefersTestRunnerThenExistingTabs()
    {
        Assert.That(ConduitGameViewFocus.GetCoverTabIndex(1, 2, 0, 3), Is.EqualTo(2));
        Assert.That(ConduitGameViewFocus.GetCoverTabIndex(1, -1, 2, 3), Is.EqualTo(2));
        Assert.That(ConduitGameViewFocus.GetCoverTabIndex(1, -1, -1, 3), Is.EqualTo(0));
        Assert.That(ConduitGameViewFocus.GetCoverTabIndex(0, -1, 0, 1), Is.EqualTo(-1));
    }

    [Test]
    public void GameViewDockTarget_UsesPreferredMainWindowOrder()
    {
        var editorAssembly = typeof(EditorWindow).Assembly;
        var windowTypes = new[]
        {
            typeof(SceneView),
            editorAssembly.GetType("UnityEditor.PreferenceSettingsWindow"),
            editorAssembly.GetType("UnityEditor.ProjectSettingsWindow"),
            editorAssembly.GetType("UnityEditor.PackageManager.UI.PackageManagerWindow"),
            editorAssembly.GetType("UnityEditor.ProfilerWindow")
        };

        Assert.That(windowTypes, Has.None.Null);
        for (int index = 0; index < windowTypes.Length; ++index)
            Assert.That(
                ConduitEditorWindowDocking.GetTargetPriority(windowTypes[index]!),
                Is.EqualTo(index)
            );
    }

    [UnityTest]
    public IEnumerator GameViewDocking_AttachesNewTabsToExistingMainWindow()
    {
        RequireInteractiveEditorWindows();

        var gameViewType = ConduitGameView.GameViewType
                           ?? throw new TypeLoadException("UnityEditor.GameView");
        var target = ConduitEditorWindowDocking.FindPreferredMainDockTarget(gameViewType);
        Assert.That(target, Is.Not.Null);
        var probe = ScriptableObject.CreateInstance<ConduitCaptureProbeWindow>();

        try
        {
            ConduitEditorWindowDocking.DockAsTab(probe, target!);
            yield return null;

            Assert.That(ConduitEditorWindowDocking.IsDockedInMainWindow(probe), Is.True);
            Assert.That(
                ConduitEditorWindowDocking.GetDockArea(probe),
                Is.SameAs(ConduitEditorWindowDocking.GetDockArea(target!))
            );
        }
        finally
        {
            probe.Close();
        }

        yield return null;
    }

    [Test]
    public void UnfocusedGameView_PrepareSkipsWhenAnotherWindowIsMaximized()
    {
        ConduitGameViewFocus.Restore();
        try
        {
            ConduitGameViewFocus.Prepare(true, true);
            Assert.That(ConduitGameViewFocus.IsPrepared, Is.False);
        }
        finally
        {
            ConduitGameViewFocus.Restore();
        }
    }

    [UnityTest]
    public IEnumerator UnfocusedGameView_PrepareAndRestorePreservesPlayBehavior()
    {
        RequireInteractiveEditorWindows();

        var editorAssembly = typeof(EditorWindow).Assembly;
        var gameViewType = editorAssembly.GetType("UnityEditor.GameView")
                           ?? throw new TypeLoadException("UnityEditor.GameView");
        var playModeViewType = editorAssembly.GetType("UnityEditor.PlayModeView")
                               ?? throw new TypeLoadException("UnityEditor.PlayModeView");
        var testRunnerWindowType = typeof(UnityEditor.TestTools.TestRunner.Api.TestRunnerApi).Assembly.GetType(
            "UnityEditor.TestTools.TestRunner.TestRunnerWindow"
        ) ?? throw new TypeLoadException("UnityEditor.TestTools.TestRunner.TestRunnerWindow");
        var behaviorProperty = playModeViewType.GetProperty("enterPlayModeBehavior")
                               ?? throw new MissingMemberException("UnityEditor.PlayModeView.enterPlayModeBehavior");
        var existingGameViews = GetWindowIds(gameViewType);
        var existingTestRunners = GetWindowIds(testRunnerWindowType);
        var previouslyFocusedWindow = EditorWindow.focusedWindow;
        var gameView = ConduitGameView.FindOrOpen();
        yield return null;

        var originalBehavior = behaviorProperty.GetValue(gameView);
        var playFocused = Enum.Parse(behaviorProperty.PropertyType, "PlayFocused");

        try
        {
            ConduitGameViewFocus.Restore();
            behaviorProperty.SetValue(gameView, playFocused);

            ConduitGameViewFocus.Prepare(true);
            yield return null;

            Assert.That(ConduitGameViewFocus.IsPrepared, Is.True);
            Assert.That(behaviorProperty.GetValue(gameView)?.ToString(), Is.EqualTo("PlayUnfocused"));
            Assert.That(ConduitEditorWindowDocking.IsDockedInMainWindow(gameView), Is.True);
            foreach (var candidate in Resources.FindObjectsOfTypeAll(testRunnerWindowType))
                if (candidate is EditorWindow testRunner
                    && !existingTestRunners.Contains(ConduitObjectId.GetObjectId(testRunner)))
                    Assert.That(
                        ConduitEditorWindowDocking.IsDockedInMainWindow(testRunner),
                        Is.True
                    );

            ConduitGameViewFocus.Restore();

            Assert.That(ConduitGameViewFocus.IsPrepared, Is.False);
            Assert.That(behaviorProperty.GetValue(gameView)?.ToString(), Is.EqualTo("PlayFocused"));
        }
        finally
        {
            ConduitGameViewFocus.Restore();
            behaviorProperty.SetValue(gameView, originalBehavior);
            CloseNewWindows(testRunnerWindowType, existingTestRunners);
            CloseNewWindows(gameViewType, existingGameViews);
            previouslyFocusedWindow?.Focus();
        }

        yield return null;

        HashSet<ulong> GetWindowIds(Type windowType)
        {
            var ids = new HashSet<ulong>();
            foreach (var candidate in Resources.FindObjectsOfTypeAll(windowType))
                if (candidate is EditorWindow window)
                    ids.Add(ConduitObjectId.GetObjectId(window));

            return ids;
        }

        void CloseNewWindows(Type windowType, HashSet<ulong> existingWindowIds)
        {
            foreach (var candidate in Resources.FindObjectsOfTypeAll(windowType))
                if (candidate is EditorWindow window
                    && !existingWindowIds.Contains(ConduitObjectId.GetObjectId(window)))
                    window.Close();
        }
    }

    [UnityTest]
    public IEnumerator LowResolutionGameView_AppliesConfiguredSizeAndRestoresPreviousSelection()
    {
        RequireInteractiveEditorWindows();

        var gameViewType = ConduitGameView.GameViewType!;
        var renderSize = gameViewType.BaseType!.GetProperty("targetSize", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var existingGameViews = new HashSet<ulong>();
        foreach (var candidate in Resources.FindObjectsOfTypeAll(gameViewType))
            if (candidate is EditorWindow window)
                existingGameViews.Add(ConduitObjectId.GetObjectId(window));
        var previouslyFocusedWindow = EditorWindow.focusedWindow;
        var gameView = ConduitGameView.FindOrOpen();
        yield return null;

        var resolution = new Vector2Int(672, 896);
        var backupsKey = "Conduit.Tests.GameViewResolution." + Guid.NewGuid().ToString("N");
        var overrides = new ConduitGameViewResolution(backupsKey);
        var presets = new GameViewPresets(GameViewPresets.CurrentGroup);
        int originalSizeIndex = GameViewPresets.SelectedIndex(gameView);
        int originalSizeCount = presets.Count;

        try
        {
            GameViewPresets.Select(gameView, 0); // Free Aspect
            var previousRenderSize = renderSize.GetValue(gameView);

            overrides.Prepare(resolution);

            Assert.That(overrides.IsPrepared, Is.True);
            Assert.That(renderSize.GetValue(gameView), Is.EqualTo((Vector2)resolution));

            overrides.Restore();

            Assert.That(overrides.IsPrepared, Is.False);
            Assert.That(GameViewPresets.SelectedIndex(gameView), Is.Zero);
            Assert.That(renderSize.GetValue(gameView), Is.EqualTo(previousRenderSize));
        }
        finally
        {
            overrides.Restore();
            GameViewPresets.Select(gameView, originalSizeIndex);
            EditorPrefs.DeleteKey(backupsKey);

            foreach (var candidate in Resources.FindObjectsOfTypeAll(gameViewType))
                if (candidate is EditorWindow window
                    && !existingGameViews.Contains(ConduitObjectId.GetObjectId(window)))
                    window.Close();

            previouslyFocusedWindow?.Focus();
            if (presets.Count == originalSizeCount + 1)
                presets.RemoveCustom(originalSizeCount);
        }

        yield return null;
    }

    [Test]
    public void GameViewAudio_PrepareAndRestorePreservesMuteState()
    {
        bool originalMute = EditorUtility.audioMasterMute;
        try
        {
            ConduitGameViewAudio.Restore();
            EditorUtility.audioMasterMute = false;

            ConduitGameViewAudio.Prepare(true);

            Assert.That(ConduitGameViewAudio.IsPrepared, Is.True);
            Assert.That(EditorUtility.audioMasterMute, Is.True);

            ConduitGameViewAudio.Restore();

            Assert.That(ConduitGameViewAudio.IsPrepared, Is.False);
            Assert.That(EditorUtility.audioMasterMute, Is.False);
        }
        finally
        {
            ConduitGameViewAudio.Restore();
            EditorUtility.audioMasterMute = originalMute;
        }
    }

    [Test]
    public void GameViewAudio_NextSessionUnmutesAfterACrashInPlayMode()
    {
        bool originalMute = EditorUtility.audioMasterMute;
        try
        {
            ConduitGameViewAudio.Restore();
            EditorUtility.audioMasterMute = false;
            ConduitGameViewAudio.Prepare(true);
            ConduitGameViewAudio.RestoreAfterCrash(); // a domain reload in the same session
            Assert.That(EditorUtility.audioMasterMute, Is.True);

            SessionState.EraseBool("Conduit.GameViewAudio.Active");
            ConduitGameViewAudio.RestoreAfterCrash();
            Assert.That(EditorUtility.audioMasterMute, Is.False);

            EditorUtility.audioMasterMute = true; // the user's own choice
            ConduitGameViewAudio.RestoreAfterCrash();
            Assert.That(EditorUtility.audioMasterMute, Is.True);
        }
        finally
        {
            ConduitGameViewAudio.Restore();
            EditorUtility.audioMasterMute = originalMute;
        }
    }

    [UnityTest]
    public IEnumerator RestoredPlayMode_ObservesAVetoOfAnExistingTransition()
    {
        var previous = OperationPersistence.RestoreActiveOperation();
        var operation = new PendingOperationState
        {
            RequestID = Guid.NewGuid().ToString("N"),
            Kind = BridgeCommandKind.PlayMode,
            CommandType = BridgeCommandTypes.PlayMode,
            ToolUsageStartedUtcTicks = DateTime.UtcNow.Ticks,
        };
        BridgeCommandResult? result = null;
        var transition = new EditorModeTransition(value => { result = value; return Task.CompletedTask; });
        int attempts = 0;

        try
        {
            OperationPersistence.ClearActiveOperation();
            EditorApplication.playModeStateChanged += VetoEntry;
            EditorApplication.isPlaying = true;
            yield return null;

            var restored = OperationPersistence.RestoreActiveOperation();
            Assert.That(restored?.ToolUsageStartedUtcTicks, Is.EqualTo(operation.ToolUsageStartedUtcTicks));
            transition.Start(restored!);
            Assert.That(result?.outcome, Is.EqualTo(ToolOutcome.Cancelled));
            Assert.That(attempts, Is.EqualTo(1));
        }
        finally
        {
            EditorApplication.playModeStateChanged -= VetoEntry;
            transition.Stop();
            if (previous != null)
                OperationPersistence.SaveActiveOperation(previous, previous.Kind);
            else
                OperationPersistence.ClearActiveOperation();
        }

        void VetoEntry(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.ExitingEditMode)
                return;
            if (++attempts == 1)
            {
                transition.Start(operation); // a client joins a change initiated by the editor
                transition.Stop(); // only the checkpoint survives a domain reload
            }
            EditorApplication.isPlaying = false;
        }
    }

    [TestCase(BridgeCommandTypes.PlayMode, true)]
    [TestCase(BridgeCommandTypes.RefreshAssetDatabase, true)]
    [TestCase(BridgeCommandTypes.RunTestsEditMode, true)]
    [TestCase(BridgeCommandTypes.ProjectSettings, true)]
    [TestCase(BridgeCommandTypes.ExecuteCode, false)]
    [TestCase(BridgeCommandTypes.Show, false)]
    public void AssemblyReloadRecovery_OnlyRestoresExplicitEditorWork(
        string commandType,
        bool expected
    )
        => Assert.That(
            OperationPersistence.CanRestore(ConduitToolRunner.ParseIncomingCommand(commandType)),
            Is.EqualTo(expected)
        );

    [Test]
    public void AssemblyReloadInterruptionDiagnostic_WarnsAboutUnknownSideEffects()
    {
        var diagnostic = ConduitToolRunner.BuildAssemblyReloadInterruptionDiagnostic(
            BridgeCommandTypes.ExecuteCode
        );

        Assert.That(diagnostic, Does.Contain(BridgeCommandTypes.ExecuteCode));
        Assert.That(diagnostic, Does.Contain("domain reload"));
        Assert.That(diagnostic, Does.Contain("side effects may have occurred"));
        Assert.That(diagnostic, Does.Contain("not re-executed"));
    }

    [Test]
    public void RestoredRefreshCompileErrorDiagnostic_IsStable()
    {
        Assert.That(
            ConduitToolRunner.BuildRestoredReimportCompileErrorDiagnostic(),
            Is.EqualTo("Asset refresh completed, but the project has compilation errors."));
    }
}
