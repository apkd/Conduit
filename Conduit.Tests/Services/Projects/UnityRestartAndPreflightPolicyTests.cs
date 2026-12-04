using System.Diagnostics;
using System.Text;

namespace Conduit;

public sealed partial class UnityRestartAndPreflightPolicyTests
{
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
        var project = CreateTempProject();
        try
        {
            Directory.CreateDirectory(Path.Combine(project, "ProjectSettings"));
            File.WriteAllText(Path.Combine(project, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.0f1");
            Directory.CreateDirectory(Path.Combine(project, "Packages"));
            File.WriteAllText(Path.Combine(project, "Packages", "manifest.json"), """{"dependencies":{"dev.tryfinally.conduit":"file:pkg"}}""");
            var logPath = Path.Combine(Directory.CreateDirectory(Path.Combine(project, "Logs")).FullName, "Editor.log");
            File.WriteAllText(logPath, "started\n");
            using var owner = ProjectRestartLock.TryAcquire(project)!;
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            var inspector = new UnityProjectEnvironmentInspector();
            var options = new ConduitOptions { StateDirectoryPath = project };
            var registry = new UnityProjectRegistry(new(options, clock), inspector, options, clock,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<UnityProjectRegistry>.Instance);
            var observer = new UnityEditorProcessController(new(Microsoft.Extensions.Logging.Abstractions.NullLogger<UnityBridgeClient>.Instance),
                inspector, registry, clock);
            var wait = observer.RestartAsync(project, true, null, null, ct);
            await Assert.That(observer.DescribeRestart(project, false)).Contains("Restarting");
            clock.Advance(TimeSpan.FromMinutes(3));
            var result = await wait.WaitAsync(ct);
            await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
            await Assert.That(result.Diagnostic!).Contains("stuck");
            await Assert.That(ProjectRestartLock.IsHeld(project)).IsTrue();
        }
        finally { Directory.Delete(project, recursive: true); }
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
