using System.Globalization;
using static Conduit.BridgeRuntimeFailureKind;

namespace Conduit;

public sealed class UnityProjectOperationsPolicyTests
{
    static readonly BridgeProjectHandshake handshake = new()
    {
        ProjectPath = @"B:\Projects\Sample",
        DisplayName = "Sample",
        UnityVersion = "6000.0.0f1",
        SessionInstanceId = "session-1",
        LastSeenUtc = new(2026, 03, 23, 10, 0, 0, TimeSpan.Zero),
    };

    [Test]
    public async Task ReplayRequestAppliesToAnyRecoverableFailureAfterTheHandshake()
    {
        await Assert.That(UnityProjectOperations.ShouldReplayRequest(Failure(SendFailed, commandSent: false))).IsTrue();
        await Assert.That(UnityProjectOperations.ShouldReplayRequest(Failure(StartAckTimedOut, commandSent: true))).IsTrue();
        await Assert.That(UnityProjectOperations.ShouldReplayRequest(Failure(ResultDisconnected, commandSent: true))).IsTrue();
        await Assert.That(UnityProjectOperations.ShouldReplayRequest(Failure(ResultTimedOut, commandSent: true))).IsTrue();
        await Assert.That(UnityProjectOperations.ShouldReplayRequest(BridgeClientResult.Failure(null, SendFailed, "disconnected", false))).IsFalse();
    }

    [Test]
    public async Task UndispatchedReplayPreservesTheInFlightCommandFailure()
    {
        var interrupted = Failure(ResultDisconnected, commandSent: true);
        var reconnectFailure = BridgeClientResult.Failure(
            null,
            ConnectTimedOut,
            "reconnect failed",
            commandSent: false
        );
        var reloaded = BridgeClientResult.Failure(handshake, SessionChanged, "reloaded", commandSent: false);
        var handshakeLost = BridgeClientResult.Failure(handshake, HandshakeDisconnected, "handshake lost", commandSent: false);

        await Assert.That(
            UnityProjectOperations.SelectReplayResult(interrupted, reconnectFailure)
        ).IsSameReferenceAs(interrupted);
        await Assert.That(
            UnityProjectOperations.SelectReplayResult(interrupted, reloaded)
        ).IsSameReferenceAs(interrupted);
        await Assert.That(
            UnityProjectOperations.SelectReplayResult(interrupted, handshakeLost)
        ).IsSameReferenceAs(interrupted);
    }

    [Test]
    public async Task SuccessfulReplaySupersedesTheInFlightCommandFailure()
    {
        var interrupted = Failure(ResultDisconnected, commandSent: true);
        var replayResult = BridgeClientResult.Success(
            handshake,
            ToolExecutionResult.Success(string.Empty),
            commandSent: true
        );

        await Assert.That(
            UnityProjectOperations.SelectReplayResult(interrupted, replayResult)
        ).IsSameReferenceAs(replayResult);
    }

    [Test]
    public async Task ReachableStatusRequiresMoreThanAHandshake()
    {
        await Assert.That(
            UnityStatusPolicy.ShouldReportReachableStatus(Failure(SendTimedOut, commandSent: false))
        ).IsTrue();
        await Assert.That(
            UnityStatusPolicy.ShouldReportReachableStatus(Failure(StartAckTimedOut, commandSent: true))
        ).IsTrue();
        await Assert.That(
            UnityStatusPolicy.ShouldReportReachableStatus(Failure(StartAckDisconnected, commandSent: true))
        ).IsFalse();
        await Assert.That(
            UnityStatusPolicy.ShouldReportReachableStatus(Failure(ResultTimedOut, commandSent: true))
        ).IsTrue();
    }

    [Test]
    public async Task UnexpectedStatusFailurePreservesLiveButUnresponsiveDiagnosticWhenAProcessMatches()
    {
        var snapshot = new UnityProjectEnvironmentSnapshot(
            "/mnt/b/src/SampleProject",
            isUnityProject: true,
            editorVersion: "6000.4.0f1",
            lockfileState: UnityProjectLockfileState.Locked,
            runningUnityProcessCount: 1,
            matchedProcess: new(1234, @"C:\Program Files\Unity\Editor\Unity.exe", "Unity.exe -projectPath \"B:\\src\\SampleProject\"")
        );

        var result = UnityProjectOperations.BuildUnexpectedStatusFailureResult(
            snapshot.ProjectPath,
            snapshot,
            hasConduitPackageSignal: true,
            "Status probing failed unexpectedly."
        );

        await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
        await Assert.That(result.Diagnostic).IsEqualTo(
            $"{UnityProjectOfflinePreflight.UnresponsiveBridgeDiagnostic} Status probing failed unexpectedly."
        );
    }

    [Test]
    public async Task UnexpectedStatusFailureDoesNotClaimAnUnresponsiveBridgeWithoutProcessEvidence()
    {
        var snapshot = new UnityProjectEnvironmentSnapshot(
            "/mnt/b/src/SampleProject",
            isUnityProject: true,
            editorVersion: "6000.4.0f1",
            lockfileState: UnityProjectLockfileState.Missing,
            runningUnityProcessCount: 0,
            matchedProcess: null
        );

        var result = UnityProjectOperations.BuildUnexpectedStatusFailureResult(
            snapshot.ProjectPath,
            snapshot,
            hasConduitPackageSignal: true,
            "Status probing failed unexpectedly."
        );

        await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
        await Assert.That(result.Diagnostic).IsEqualTo("Status probing failed unexpectedly.");
    }

    [Test]
    public async Task UnexpectedStatusFailureReportsMissingPackageWhenNoPackageSignalExists()
    {
        var snapshot = new UnityProjectEnvironmentSnapshot(
            "/mnt/b/src/SampleProject",
            isUnityProject: true,
            editorVersion: "6000.4.0f1",
            lockfileState: UnityProjectLockfileState.Missing,
            runningUnityProcessCount: 0,
            matchedProcess: null
        );

        var result = UnityProjectOperations.BuildUnexpectedStatusFailureResult(
            snapshot.ProjectPath,
            snapshot,
            hasConduitPackageSignal: false,
            "Status probing failed unexpectedly."
        );

        await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
        await Assert.That(result.Diagnostic).IsEqualTo(
            $"{UnityProjectOfflinePreflight.MissingPackageDiagnostic} Status probing failed unexpectedly."
        );
    }

    [Test]
    public async Task CommandFailureReportsMissingPackageWhenConnectionTimesOutWithoutPackageSignal()
    {
        var snapshot = new UnityProjectEnvironmentSnapshot(
            "/mnt/b/src/SampleProject",
            isUnityProject: true,
            editorVersion: "6000.4.0f1",
            lockfileState: UnityProjectLockfileState.Missing,
            runningUnityProcessCount: 0,
            matchedProcess: null
        );
        var connectionFailure = BridgeClientResult.Failure(
            handshake: null,
            ConnectTimedOut,
            "Could not establish a Unity connection.",
            commandSent: false
        );

        var result = UnityProjectOperations.ToToolExecutionResult(
            snapshot.ProjectPath,
            BridgeCommandTypes.RefreshAssetDatabase,
            connectionFailure,
            TimeSpan.FromSeconds(5),
            new UnityProjectEnvironmentInspector(),
            snapshot
        );

        await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
        await Assert.That(result.Diagnostic).IsEqualTo(UnityProjectOfflinePreflight.MissingPackageDiagnostic);
    }

    [Test]
    public async Task RefreshAssetDatabaseSafeModeDiagnosticAddsRestartGuidance()
    {
        var diagnostic = UnityProjectOperations.FormatBlockedDiagnosticForCommand(
            BridgeCommandTypes.RefreshAssetDatabase,
            UnityProjectEnvironmentProbe.SafeModeDiagnostic
        );

        await Assert.That(diagnostic).IsEqualTo(
            "The Unity Editor is in safe mode. (To recompile scripts in safe mode, use the `restart` tool.)"
        );
    }

    [Test]
    public async Task OtherCommandsUseGenericSafeModeDiagnostic()
    {
        var diagnostic = UnityProjectOperations.FormatBlockedDiagnosticForCommand(
            BridgeCommandTypes.Status,
            UnityProjectEnvironmentProbe.SafeModeDiagnostic
        );

        await Assert.That(diagnostic).IsEqualTo("The Unity Editor is in safe mode.");
    }

    [Test]
    public async Task ProbeStatusRequiresAnActualCommandResult()
    {
        await Assert.That(
            UnityStatusPolicy.ShouldUseProbeExecutionForStatus(BridgeClientResult.Connected(handshake))
        ).IsFalse();
        await Assert.That(
            UnityStatusPolicy.ShouldUseProbeExecutionForStatus(
                BridgeClientResult.Success(handshake, ToolExecutionResult.Success("{}"))
            )
        ).IsTrue();
    }

    [Test]
    public async Task StatusDiagnosticsUseNeutralUnityProcessLabel()
    {
        var snapshot = new UnityProjectEnvironmentSnapshot(
            "/mnt/b/src/SampleProject",
            isUnityProject: true,
            editorVersion: "6000.4.0f1",
            lockfileState: UnityProjectLockfileState.Locked,
            runningUnityProcessCount: 1,
            matchedProcess: new(1234, "/home/apk/Unity/Hub/Editor/6000.4.0f1/Editor/Unity", "Unity -projectPath \"/mnt/b/src/SampleProject\"")
        );

        var text = UnityProjectStatusFormatter.FormatPingFailure(
            snapshot,
            ToolExecutionResult.NotConnected(snapshot.ProjectPath, "offline"),
            processRuntime: null,
            CompilationDiagnosticSummary.Empty,
            editorLogPath: null
        );

        await Assert.That(text).Contains("Unity editor processes running: 1");
        await Assert.That(text).DoesNotContain("Unity.exe processes");
    }

    [Test]
    public async Task BridgeCommandPolicies_AreRegistered()
    {
        await Assert.That(BridgeCommandKinds.Parse(BridgeCommandTypes.ViewBurstAsm)).IsEqualTo(BridgeCommandKind.ViewBurstAsm);
        await Assert.That(UnityToolTimeouts.ForCommand(BridgeCommandKind.ViewBurstAsm)).IsEqualTo(TimeSpan.FromMinutes(5));
        await Assert.That(BridgeCommandKinds.Parse(BridgeCommandTypes.ReimportAssets)).IsEqualTo(BridgeCommandKind.ReimportAssets);
        await Assert.That(UnityToolTimeouts.ForCommand(BridgeCommandKind.ReimportAssets)).IsEqualTo(TimeSpan.FromMinutes(10));
        await Assert.That(BridgeCommandKinds.Parse(BridgeCommandTypes.Reflect)).IsEqualTo(BridgeCommandKind.Reflect);
        await Assert.That(UnityToolTimeouts.ForCommand(BridgeCommandKind.Reflect)).IsEqualTo(TimeSpan.FromSeconds(90));
        await Assert.That(BridgeCommandKinds.Parse(BridgeCommandTypes.ProjectSettings)).IsEqualTo(BridgeCommandKind.ProjectSettings);
        await Assert.That(UnityToolTimeouts.ForCommand(BridgeCommandKind.ProjectSettings)).IsEqualTo(TimeSpan.FromMinutes(20));
        await Assert.That(BridgeCommandKinds.Parse(BridgeCommandTypes.ProfilerRecord)).IsEqualTo(BridgeCommandKind.ProfilerRecord);
        await Assert.That(UnityToolTimeouts.ForCommand(BridgeCommandKind.ProfilerRecord)).IsEqualTo(TimeSpan.FromMinutes(2));
        await Assert.That(BridgeCommandKinds.Parse(BridgeCommandTypes.ProfilerOverview)).IsEqualTo(BridgeCommandKind.ProfilerOverview);
        await Assert.That(UnityToolTimeouts.ForCommand(BridgeCommandKind.ProfilerOverview)).IsEqualTo(TimeSpan.FromSeconds(90));
        await Assert.That(BridgeCommandKinds.Parse(BridgeCommandTypes.ProfilerBrowse)).IsEqualTo(BridgeCommandKind.ProfilerBrowse);
        await Assert.That(UnityToolTimeouts.ForCommand(BridgeCommandKind.ProfilerBrowse)).IsEqualTo(TimeSpan.FromSeconds(90));
        await Assert.That(BridgeCommandKinds.Parse(BridgeCommandTypes.RecordSession)).IsEqualTo(BridgeCommandKind.Record);
    }

    [Test]
    [Arguments(1.25, true)]
    [Arguments(null, false)]
    public async Task RecordArgs_UseInvariantWireValues(double? duration, bool audio)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pl-PL");
            var args = UnityProjectOperations.BuildRecordArgs(
                target: "game_view",
                durationSeconds: duration,
                adjustDeltaTime: true,
                frameRate: 60,
                resolutionScale: 0.5f,
                format: "x265",
                crf: 23,
                audio: audio
            );

            var values = args.Select(a => a.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
            var seconds = values["duration_seconds"];
            double? parsed = seconds == "" ? null : double.Parse(seconds, CultureInfo.InvariantCulture);
            await Assert.That(parsed).IsEqualTo(duration);
            await Assert.That(bool.Parse(values["audio"])).IsEqualTo(audio);
            await Assert.That(float.Parse(values["resolution_scale"], CultureInfo.InvariantCulture)).IsEqualTo(0.5f);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RecordingWaitStaysBoundToOneSessionWhenAnotherWaitIsCancelled(bool replaced, CancellationToken ct)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var cancel = new CancellationTokenSource();
        var first = Wait(cancel.Token);
        var second = Wait(ct);
        cancel.Cancel();
        await Assert.That(async () => await first).Throws<OperationCanceledException>();
        await Assert.That(second.IsCompleted).IsFalse();

        clock.Advance(TimeSpan.FromSeconds(2));
        var result = await second.WaitAsync(ct);
        await Assert.That(result.Outcome).IsEqualTo(replaced ? ToolOutcome.Exception : ToolOutcome.Success);

        Task<ToolExecutionResult> Wait(CancellationToken token) =>
            UnityProjectOperations.WaitForRecordingAsync((command, _) =>
            {
                var payload = command.Target switch
                {
                    null => """{"id":"a","pending":true,"message":"recording"}""",
                    "a" when replaced => """{"id":"b","pending":false,"message":"wrong session"}""",
                    "a" => """{"id":"a","pending":false,"message":"complete"}""",
                    _ => throw new InvalidOperationException("Unexpected recording ID."),
                };
                return Task.FromResult(ToolExecutionResult.Success("", payload));
            }, TimeSpan.FromMinutes(1), clock, token);
    }

    [Test]
    public async Task RecordingStopRetainsUnityLogsWhenEncodingFails(CancellationToken ct)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var stop = ToolExecutionResult.Success("", """{"id":"a","pending":true,"message":"saving"}""",
            backgroundLogs: "Unity warning before stop");
        var failure = ToolExecutionResult.FromException(new IOException("Encoder stopped"), "");
        var waiting = UnityProjectOperations.WaitForRecordingAsync(
            (command, _) => Task.FromResult(command.Target == null ? stop : failure),
            TimeSpan.FromMinutes(1), clock, ct, stop: true);
        clock.Advance(TimeSpan.FromSeconds(2));

        var result = await waiting.WaitAsync(ct);
        await Assert.That(result.Outcome).IsEqualTo(failure.Outcome);
        await Assert.That(result.Exception).IsEqualTo(failure.Exception);
        await Assert.That(result.BackgroundLogs).IsEqualTo(stop.BackgroundLogs);
    }

    [Test]
    public async Task RecordingWaitReturnsProgressAtTheClientDeadline(CancellationToken ct)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var wait = UnityProjectOperations.WaitForRecordingAsync(
            (_, _) => Task.FromResult(ToolExecutionResult.Success("", """{"id":"a","pending":true,"message":"still recording"}""")),
            TimeSpan.FromSeconds(5), clock, ct);
        clock.Advance(TimeSpan.FromSeconds(5));

        var result = await wait.WaitAsync(ct);
        await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.Success);
        await Assert.That(result.ReturnValue).Contains("still recording");
    }

    [Test]
    public async Task ProfilerRecordArgs_IncludeCaptureDelay()
    {
        var args = UnityProjectOperations.BuildProfilerRecordArgs(
            ProfilerRecordAction.Capture,
            frames: 120,
            delaySeconds: 1.5,
            target: "play_mode",
            fileName: "capture"
        );

        var expected = """
            action=capture
            frames=120
            delay_seconds=1.5
            target=play_mode
            file_name=capture
            """.ReplaceLineEndings("\n");

        await Assert.That(string.Join("\n", args)).IsEqualTo(expected);
    }

    [Test]
    public async Task ReflectValidation_RejectsMissingModeBeforeQueueingUnityWork()
    {
        var result = UnityProjectOperations.ValidateReflectRequest(" ");

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Outcome).IsEqualTo(ToolOutcome.Exception);
        await Assert.That(result.Diagnostic).IsEqualTo(UnityProjectOperations.ReflectMissingModeDiagnostic);
        await Assert.That(result.Diagnostic).Contains("interfaces");
        await Assert.That(result.Diagnostic).Contains("delegates");
    }

    [Test]
    public async Task RefreshRecoveryTreatsUpdatingAsBusy()
    {
        await Assert.That(RefreshAssetDatabaseRecoveryCoordinator.IsRefreshStillBusy(new() { IsUpdating = true })).IsTrue();
        await Assert.That(RefreshAssetDatabaseRecoveryCoordinator.IsRefreshStillBusy(new() { IsCompiling = true })).IsTrue();
        await Assert.That(RefreshAssetDatabaseRecoveryCoordinator.IsRefreshStillBusy(new() { ActiveCommandType = BridgeCommandTypes.RefreshAssetDatabase })).IsTrue();
        await Assert.That(RefreshAssetDatabaseRecoveryCoordinator.IsRefreshStillBusy(new() { ActiveCommandType = BridgeCommandTypes.ReimportAssets })).IsTrue();
        await Assert.That(RefreshAssetDatabaseRecoveryCoordinator.IsRefreshStillBusy(new())).IsFalse();
    }

    [Test]
    public async Task RefreshTimeoutDiagnosticIncludesLastObservedStateWithoutEditorLogActivity()
    {
        var diagnostic = RefreshAssetDatabaseRecoveryCoordinator.BuildTimeoutDiagnostic(
            BridgeCommandTypes.RefreshAssetDatabase,
            TimeSpan.FromMinutes(10),
            acknowledged: true,
            lastObservedState: "is_compiling=false, is_updating=true, active_command_type='refresh_asset_database'",
            lastStatusIssue: null
        );

        await Assert.That(diagnostic).Contains("Last observed status: is_compiling=false, is_updating=true, active_command_type='refresh_asset_database'.");
        await Assert.That(diagnostic).DoesNotContain("Editor.log activity");
    }

    [Test]
    public async Task ExecuteCodePolicyRejectsAssetDatabaseRefresh()
    {
        await Assert.That(UnityProjectOperations.CallsAssetDatabaseRefresh("UnityEditor.AssetDatabase.Refresh();")).IsTrue();
    }

    [Test]
    public async Task ExecuteCodePolicyRejectsImportedAssetDatabaseRefresh()
    {
        await Assert.That(UnityProjectOperations.CallsAssetDatabaseRefresh("AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);")).IsTrue();
    }

    [Test]
    public async Task ExecuteCodePolicyRejectsAssetDatabaseRefreshWithWhitespace()
    {
        await Assert.That(UnityProjectOperations.CallsAssetDatabaseRefresh("UnityEditor . AssetDatabase . Refresh ();")).IsTrue();
    }

    [Test]
    public async Task ExecuteCodePolicyAllowsUnrelatedSnippets()
    {
        await Assert.That(UnityProjectOperations.CallsAssetDatabaseRefresh("Debug.Log(42);")).IsFalse();
        await Assert.That(UnityProjectOperations.AssetDatabaseRefreshDiagnostic).Contains("`refresh_asset_database` tool instead");
    }

    static BridgeClientResult Failure(BridgeRuntimeFailureKind failureKind, bool commandSent) =>
        BridgeClientResult.Failure(handshake, failureKind, "diagnostic", commandSent);
}
