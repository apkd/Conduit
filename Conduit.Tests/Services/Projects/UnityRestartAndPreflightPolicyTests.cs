using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;

namespace Conduit;

public sealed partial class UnityRestartAndPreflightPolicyTests
{
    [Test]
    public async Task SharedRestartPromptCanBeConfirmedOncePerCaller(CancellationToken ct)
    {
        var confirmations = new RestartConfirmations(TimeProvider.System);
        var first = RestartConfirmations.Key("project", null, null, new("a", "s"));
        var second = RestartConfirmations.Key("project", null, null, new("b", "s"));
        var target = new RestartTarget(new(42, DateTimeOffset.UtcNow));
        var shared = new ToolExecutionResult { RestartPrompt = new(target) };
        var delayed = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateWaiter = confirmations.RunAsync(first, ct, _ => delayed.Task);
        await confirmations.RunAsync(first, ct, _ => Task.FromResult(shared));
        await confirmations.RunAsync(second, ct, _ => Task.FromResult(shared));
        await Assert.That(await Repeat(first)).IsEqualTo(target);
        await Assert.That(await Repeat(second)).IsEqualTo(target);
        delayed.SetResult(shared);
        await lateWaiter;
        await Assert.That(await Repeat(first)).IsNull();

        async Task<RestartTarget?> Repeat(OperationKey key)
        {
            RestartTarget? result = null;
            await confirmations.RunAsync(key, ct, approval =>
            {
                result = approval;
                return Task.FromResult(ToolExecutionResult.Success(""));
            });
            return result;
        }
    }

    [Test]
    public async Task CollectingAStallStartsTheConfirmationWindowWithoutRepeatingTheRestart(CancellationToken ct)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var waits = new ClientOperationWaits(TimeSpan.FromSeconds(4), clock, ct);
        var confirmations = new RestartConfirmations(clock);
        var key = RestartConfirmations.Key("project", null, null, default);
        var target = new RestartTarget(new(42, clock.GetUtcNow()), new EditorLogSnapshot(128, clock.GetUtcNow()));
        var launch = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        List<RestartTarget?> attempts = [];

        var progress = Call();
        clock.Advance(TimeSpan.FromSeconds(3));
        await Assert.That((await progress).Outcome).IsEqualTo(ToolOutcome.Success);
        launch.SetResult(new() { Outcome = ToolOutcome.NotConnected, RestartPrompt = new(target) });
        clock.Advance(RestartConfirmations.Window + TimeSpan.FromSeconds(1));
        await Assert.That((await Call()).Outcome).IsEqualTo(ToolOutcome.NotConnected);
        await Assert.That(attempts.Count).IsEqualTo(1);
        await Call();
        await Call();
        await Assert.That(attempts.SequenceEqual([null, target, null])).IsTrue();

        Task<ToolExecutionResult> Call() => confirmations.RunAsync(key, ct, approved => waits.RunAsync(key, _ =>
        {
            attempts.Add(approved);
            return attempts.Count == 1 ? launch.Task : Task.FromResult(ToolExecutionResult.Success(""));
        }, () => "Starting", ct, retry: result => result.Outcome == ToolOutcome.Timeout));
    }

    [Test]
    public async Task ConcurrentCancelledAndExpiredRestartRequestsDoNotAuthorizeShutdown(CancellationToken ct)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var confirmations = new RestartConfirmations(clock);
        var key = RestartConfirmations.Key("project", null, null, default);
        var target = new RestartTarget(new(42, clock.GetUtcNow()));
        var reply = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = confirmations.RunAsync(key, ct, _ => reply.Task);
        var concurrent = confirmations.RunAsync(key, ct, approved =>
        {
            if (approved.HasValue)
                throw new InvalidOperationException("An overlapping request cannot authorize shutdown.");
            return reply.Task;
        });
        reply.SetResult(new() { RestartPrompt = new(target) });
        await Task.WhenAll(first, concurrent);
        clock.Advance(RestartConfirmations.Window + TimeSpan.FromSeconds(1));
        using var cancelled = new CancellationTokenSource();
        RestartTarget? expired = null;
        await confirmations.RunAsync(key, cancelled.Token, approved =>
        {
            expired = approved;
            cancelled.Cancel();
            return Task.FromResult(new ToolExecutionResult { RestartPrompt = new(target) });
        });
        await Assert.That(expired).IsNull();
        var result = await confirmations.RunAsync(key, ct, approved =>
            Task.FromResult(new ToolExecutionResult { Outcome = approved.HasValue ? ToolOutcome.Success : ToolOutcome.NotConnected }));
        await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
    }

    [Test]
    public async Task PrepareRestartLogPathClearsExistingLogContent()
    {
        var projectPath = CreateTempProject();
        try
        {
            var logDirectoryPath = Path.Combine(projectPath, "Logs");
            Directory.CreateDirectory(logDirectoryPath);
            var logPath = Path.Combine(logDirectoryPath, "Editor.log");
            await File.WriteAllTextAsync(
                logPath,
                """
                ## Script Compilation Error
                stale error
                """
            );

            UnityEditorProcessController.PrepareRestartLogPath(logPath);

            await Assert.That(File.Exists(logPath)).IsTrue();
            await Assert.That(new FileInfo(logPath).Length).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(projectPath, recursive: true);
        }
    }

    [Test]
    public async Task SafeModeBlockedPreflightPreservesSafeModeDiagnostic()
    {
        var snapshot = new UnityProjectEnvironmentSnapshot(
            "/mnt/b/src/SampleProject",
            isUnityProject: true,
            editorVersion: "6000.4.0f1",
            lockfileState: UnityProjectLockfileState.Locked,
            runningUnityProcessCount: 1,
            matchedProcess: new(1234, @"C:\Program Files\Unity\Editor\Unity.exe", "Unity.exe -projectPath \"B:\\src\\SampleProject\"")
        );

        const string safeModeDiagnostic = "Unity editor appears to be in Safe Mode.";
        var connectTimeout = BridgeClientResult.Failure(
            handshake: null,
            BridgeRuntimeFailureKind.ConnectTimedOut,
            "timeout",
            commandSent: false
        );

        var blockedDiagnostic = UnityProjectOfflinePreflight.ResolveBlockedDiagnostic(
            snapshot,
            connectTimeout,
            safeModeDiagnostic,
            hasConduitPackageSignal: true
        );

        await Assert.That(blockedDiagnostic).IsEqualTo(safeModeDiagnostic);
    }

    [Test]
    [Arguments(false, false, false, UnityProjectOfflinePreflight.InvalidProjectDiagnostic)]
    [Arguments(true, false, false, UnityProjectOfflinePreflight.MissingPackageDiagnostic)]
    [Arguments(true, false, true, UnityProjectOfflinePreflight.OfflineDiagnostic)]
    [Arguments(true, true, false, UnityProjectOfflinePreflight.MissingPackageDiagnostic)]
    [Arguments(true, true, true, UnityProjectOfflinePreflight.UnresponsiveBridgeDiagnostic)]
    public async Task BlockedPreflightDistinguishesProjectProcessAndPackageState(
        bool isUnityProject,
        bool hasMatchedProcess,
        bool hasConduitPackageSignal,
        string expectedDiagnostic
    )
    {
        var snapshot = new UnityProjectEnvironmentSnapshot(
            "/mnt/b/src/SampleProject",
            isUnityProject: isUnityProject,
            editorVersion: "6000.4.0f1",
            lockfileState: hasMatchedProcess ? UnityProjectLockfileState.Locked : UnityProjectLockfileState.Missing,
            runningUnityProcessCount: hasMatchedProcess ? 1 : 0,
            matchedProcess: hasMatchedProcess
                ? new(1234, @"C:\Program Files\Unity\Editor\Unity.exe", "Unity.exe -projectPath \"B:\\src\\SampleProject\"")
                : null
        );

        var connectTimeout = BridgeClientResult.Failure(
            handshake: null,
            BridgeRuntimeFailureKind.ConnectTimedOut,
            "timeout",
            commandSent: false
        );

        var blockedDiagnostic = UnityProjectOfflinePreflight.ResolveBlockedDiagnostic(
            snapshot,
            connectTimeout,
            safeModeDiagnostic: null,
            hasConduitPackageSignal
        );

        await Assert.That(blockedDiagnostic).IsEqualTo(expectedDiagnostic);
    }

    [Test]
    public async Task MatchedProcessWithSpecificBridgeFailurePreservesFailureDiagnostic()
    {
        var snapshot = new UnityProjectEnvironmentSnapshot(
            "/mnt/b/src/SampleProject",
            isUnityProject: true,
            editorVersion: "6000.4.0f1",
            lockfileState: UnityProjectLockfileState.Locked,
            runningUnityProcessCount: 1,
            matchedProcess: new(1234, @"C:\Program Files\Unity\Editor\Unity.exe", "Unity.exe -projectPath \"B:\\src\\SampleProject\"")
        );

        var invalidHandshake = BridgeClientResult.Failure(
            handshake: null,
            BridgeRuntimeFailureKind.InvalidHandshake,
            "Unity returned an invalid hello handshake for '/mnt/b/src/SampleProject'.",
            commandSent: false
        );

        var blockedDiagnostic = UnityProjectOfflinePreflight.ResolveBlockedDiagnostic(
            snapshot,
            invalidHandshake,
            safeModeDiagnostic: null,
            hasConduitPackageSignal: true
        );

        await Assert.That(blockedDiagnostic).IsEqualTo("Unity returned an invalid hello handshake for '/mnt/b/src/SampleProject'.");
    }

    [Test]
    public async Task ProtocolMismatchPreservesItsCompatibilityDiagnostic()
    {
        var snapshot = new UnityProjectEnvironmentSnapshot(
            "/mnt/b/src/SampleProject",
            isUnityProject: true,
            editorVersion: "6000.4.0f1",
            lockfileState: UnityProjectLockfileState.Locked,
            runningUnityProcessCount: 1,
            matchedProcess: new(1234, @"C:\Program Files\Unity\Editor\Unity.exe", "Unity.exe -projectPath \"B:\\src\\SampleProject\"")
        );
        var diagnostic = BridgeContract.FormatProtocolMismatch(
            BridgeProtocol.Version,
            BridgeProtocol.Version - 1
        );
        var mismatch = BridgeClientResult.Failure(
            handshake: null,
            BridgeRuntimeFailureKind.ProtocolMismatch,
            diagnostic,
            commandSent: false
        );

        var blockedDiagnostic = UnityProjectOfflinePreflight.ResolveBlockedDiagnostic(
            snapshot,
            mismatch,
            safeModeDiagnostic: null,
            hasConduitPackageSignal: true
        );

        await Assert.That(blockedDiagnostic).IsEqualTo(diagnostic);
        await Assert.That(
            UnityStatusPolicy.ShouldWaitForStatusProgressWindow(snapshot, mismatch)
        ).IsFalse();
    }

    [Test]
    public async Task HasExitedReturnsTrueForExitedProcess()
    {
        using var process = StartShortLivedProcess();
        process.WaitForExit();

        await Assert.That(UnityEditorProcessController.HasExited(process)).IsTrue();
    }

    [Test]
    public async Task PreserveSceneBackupsCopiesRenamesAndDeletesOriginalFiles()
    {
        var projectPath = CreateTempProject();
        try
        {
            var backupDirectoryPath = Path.Combine(projectPath, "Temp", "__Backupscenes");
            Directory.CreateDirectory(backupDirectoryPath);
            var backupFilePath = Path.Combine(backupDirectoryPath, "SampleScene.backup");
            File.WriteAllText(backupFilePath, "scene-backup");

            var copiedPaths = UnityEditorProcessController.PreserveSceneBackups(projectPath);

            var recoveryFilePath = Path.Combine(projectPath, "Assets", "_Recovery", "SampleScene.unity");
            var copiedPath = await Assert.That(copiedPaths).HasSingleItem();
            await Assert.That(copiedPath).IsEqualTo(recoveryFilePath);
            await Assert.That(File.Exists(recoveryFilePath)).IsTrue();
            await Assert.That(File.ReadAllText(recoveryFilePath)).IsEqualTo("scene-backup");
            await Assert.That(File.Exists(backupFilePath)).IsFalse();
            await Assert.That(Directory.Exists(backupDirectoryPath)).IsFalse();
        }
        finally
        {
            Directory.Delete(projectPath, recursive: true);
        }
    }

    [Test]
    public async Task PreserveSceneBackupsAvoidsRecoveryNameCollisions()
    {
        var projectPath = CreateTempProject();
        try
        {
            var backupDirectoryPath = Path.Combine(projectPath, "Temp", "__Backupscenes");
            var recoveryDirectoryPath = Path.Combine(projectPath, "Assets", "_Recovery");
            Directory.CreateDirectory(backupDirectoryPath);
            Directory.CreateDirectory(recoveryDirectoryPath);
            File.WriteAllText(Path.Combine(recoveryDirectoryPath, "SampleScene.unity"), "existing-scene");
            File.WriteAllText(Path.Combine(backupDirectoryPath, "SampleScene.backup"), "first-backup");
            File.WriteAllText(Path.Combine(backupDirectoryPath, "SampleScene.unity.backup"), "second-backup");

            var copiedPaths = UnityEditorProcessController.PreserveSceneBackups(projectPath);

            await Assert.That(copiedPaths.Length).IsEqualTo(2);
            foreach (var path in copiedPaths)
            {
                await Assert.That(path).StartsWith(recoveryDirectoryPath).WithComparison(StringComparison.OrdinalIgnoreCase);
                await Assert.That(path).EndsWith(".unity").WithComparison(StringComparison.OrdinalIgnoreCase);
                await Assert.That(path).IsNotEqualTo(Path.Combine(recoveryDirectoryPath, "SampleScene.unity"));
                await Assert.That(File.Exists(path)).IsTrue();
            }

            await Assert.That(File.ReadAllText(Path.Combine(recoveryDirectoryPath, "SampleScene.unity"))).IsEqualTo("existing-scene");
            await Assert.That(
                    copiedPaths
                        .Select(File.ReadAllText)
                        .OrderBy(static value => value, StringComparer.Ordinal)
                        .ToArray()
                )
                .IsEquivalentTo(new[] { "first-backup", "second-backup" });
        }
        finally
        {
            Directory.Delete(projectPath, recursive: true);
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task StalledForeignRestartIsReportedWithoutTakingOver(CancellationToken ct)
    {
        var project = CreateRestartProject();
        try
        {
            using var owner = ProjectRestartLock.TryAcquire(project)!;
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            var observer = CreateRestartController(project, clock, out _);
            var wait = observer.RestartAsync(project, true, null, null, ct);
            await Assert.That(observer.DescribeRestart(project, false)).Contains("Restarting");
            clock.Advance(TimeSpan.FromMinutes(3));
            var result = await wait.WaitAsync(ct);
            await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
            await Assert.That(result.Diagnostic!).Contains("restart lock");
            await Assert.That(ProjectRestartLock.IsHeld(project)).IsTrue();
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Test]
    [Arguments(true, true, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(false, false, false)]
    [Arguments(true, true, true)]
    [Timeout(60_000)]
    public async Task ReleasedLockRequiresConfirmationOfAnUnchangedStalledReplacement(
        bool recordedByObserver, bool stalled, bool resumed, CancellationToken ct)
    {
        var project = CreateRestartProject();
        Process? editor = null;
        try
        {
            var logPath = UnityEditorLogProbe.GetRestartLogPath(project);
            editor = StartWaitingEditor(project, logPath);
            var runtime = new UnityEditorProcessRuntimeInfo(editor.Id, editor.StartTime);
            var clock = new FakeTimeProvider(runtime.StartedAtUtc.AddDays(1));
            var controller = CreateRestartController(project, clock, out var registry);
            if (recordedByObserver)
            {
                using var previous = ProjectRestartLock.TryAcquire(project)!;
                previous.Remember(runtime, Guid.Empty);
            }
            else
                await registry.UpdateFromHandshakeAsync(new()
                {
                    ProjectPath = project,
                    EditorProcessId = int.MaxValue,
                    LastSeenUtc = runtime.StartedAtUtc.AddMinutes(-1),
                }, ct);

            const string errors = "## Script Compilation Error\nAssets/Broken.cs(1,1): error CS0001: Broken\n";
            var log = stalled ? "Starting\n" : errors;
            File.WriteAllText(logPath, log);
            if (!stalled)
                File.SetLastWriteTimeUtc(logPath, clock.GetUtcNow().UtcDateTime);

            // another owner still holds the project when the stalled process exits
            using var projectClaim = File.Create(Path.Combine(project, "Temp", "UnityLockfile"));
            var confirmations = new RestartConfirmations(clock);
            var key = RestartConfirmations.Key(project, null, null, default);
            var result = await Call();
            await Assert.That(editor.HasExited).IsFalse();
            if (stalled)
            {
                await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
                await Assert.That(result.Diagnostic!).Contains("unity.restart");
                if (resumed)
                {
                    log += errors;
                    File.WriteAllText(logPath, log);
                    File.SetLastWriteTimeUtc(logPath, clock.GetUtcNow().UtcDateTime);
                }
                result = await Call();
            }

            var replaced = stalled && !resumed;
            await Assert.That(editor.HasExited).IsEqualTo(replaced);
            await Assert.That(result.Outcome).IsEqualTo(replaced ? ToolOutcome.NotConnected : ToolOutcome.CompileError);
            if (replaced)
                await Assert.That(result.Diagnostic!).Contains("duplicate");
            await Assert.That(File.ReadAllText(logPath)).IsEqualTo(log);

            Task<ToolExecutionResult> Call() => confirmations.RunAsync(key, ct,
                confirmed => controller.RestartAsync(project, false, null, null, ct, confirmed: confirmed));
        }
        finally
        {
            if (editor is { HasExited: false })
            {
                editor.Kill();
                editor.WaitForExit();
            }
            editor?.Dispose();
            Directory.Delete(project, recursive: true);
        }
    }

    internal static Process StartWaitingEditor(string project, string logPath)
    {
        var windows = OperatingSystem.IsWindows();
        var executable = Path.Combine(project, windows ? "Unity.exe" : "Unity");
        if (windows)
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), executable);
        else
            File.CreateSymbolicLink(executable, "/bin/sh");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true };
        foreach (var argument in windows ? new[] { "/d", "/q", "/k", "rem" } : ["-s", "--"])
            info.ArgumentList.Add(argument);
        info.ArgumentList.Add("-projectPath");
        info.ArgumentList.Add(project);
        info.ArgumentList.Add("-logFile");
        info.ArgumentList.Add(logPath);
        return Process.Start(info)!;
    }

    internal static string CreateRestartProject()
    {
        var project = CreateTempProject();
        Directory.CreateDirectory(Path.Combine(project, "ProjectSettings"));
        File.WriteAllText(Path.Combine(project, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.0f1");
        Directory.CreateDirectory(Path.Combine(project, "Packages"));
        File.WriteAllText(Path.Combine(project, "Packages", "manifest.json"), """{"dependencies":{"dev.tryfinally.conduit":"file:pkg"}}""");
        Directory.CreateDirectory(Path.Combine(project, "Logs"));
        return project;
    }

    internal static UnityEditorProcessController CreateRestartController(string project, TimeProvider clock, out UnityProjectRegistry registry)
    {
        var inspector = new UnityProjectEnvironmentInspector();
        var options = new ConduitOptions { StateDirectoryPath = project };
        registry = new(new(options, clock), inspector, options, clock, NullLogger<UnityProjectRegistry>.Instance);
        return new(new(NullLogger<UnityBridgeClient>.Instance), inspector, registry, clock);
    }

    [Test]
    public async Task RestartCountsRecentLinesAndRecognizesAQuietEditor()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "old log\n");
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            var log = new EditorLogProgress(path, clock);
            File.AppendAllText(path, "importing\ncompiling\n");
            log.Sample();
            clock.Advance(TimeSpan.FromSeconds(61));
            await Assert.That(log.Describe()).Contains("2 lines in the last 3 minutes");
            File.AppendAllText(path, "reloading\n");
            log.Sample();
            log.Sample();
            await Assert.That(log.Describe()).Contains("1 line in the last minute");
            clock.Advance(TimeSpan.FromMinutes(3));
            await Assert.That(log.IsQuiet).IsTrue();
            await Assert.That(log.Describe()).Contains("0 lines in the last 3 minutes");
            File.WriteAllText(path, "new\n");
            log.Sample();
            await Assert.That(log.IsQuiet).IsFalse();
            await Assert.That(log.Describe()).Contains("1 line in the last minute");
            File.Delete(path);
            log.Sample();
            await Assert.That(log.Describe()).Contains("unavailable");
        }
        finally { File.Delete(path); }
    }

    static Process StartShortLivedProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            return Process.Start(
                new ProcessStartInfo("cmd", "/c exit 0")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            )!;
        }

        return Process.Start(
            new ProcessStartInfo("/bin/sh", "-c true")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        )!;
    }

    static string CreateTempProject()
    {
        var projectPath = Path.Combine(Path.GetTempPath(), $"conduit-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(projectPath, "Assets"));
        Directory.CreateDirectory(Path.Combine(projectPath, "Temp"));
        return projectPath;
    }
}
