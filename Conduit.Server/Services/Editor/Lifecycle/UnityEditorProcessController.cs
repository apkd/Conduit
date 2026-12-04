using System.Diagnostics;
using System.Text;
using System.Collections.Concurrent;

namespace Conduit;

public sealed partial class UnityEditorProcessController(
    UnityBridgeClient bridgeClient,
    UnityProjectEnvironmentInspector environmentInspector,
    UnityProjectRegistry projectRegistry,
    TimeProvider clock)
{
    readonly Guid owner = Guid.NewGuid();
    readonly ConcurrentDictionary<string, EditorLogProgress> restarts = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, EditorLogProgress> observedLocks = new(StringComparer.OrdinalIgnoreCase);
    internal const string RestartedProcessExitedDiagnostic = "The restarted Unity process has shut down or crashed.";

    internal async Task<ToolExecutionResult> RestartAsync(
        string projectPath,
        bool trackUsage,
        IReadOnlyList<string>? editorArguments,
        IReadOnlyDictionary<string, string?>? environmentVariables,
        CancellationToken ct
    )
    {
        ValidateEditorArguments(editorArguments);
        UnityEditorLaunchEnvironment.ValidateRestartEnvironmentOverrides(environmentVariables);

        // the replacement editor can recover this per-call state only from its launch environment.
        long? restartStartedUtcTicks = trackUsage ? DateTime.UtcNow.Ticks : null;
        var builder = new StringBuilder();
        var restartLogPath = environmentInspector.GetRestartLogPath(projectPath);
        Process? editorProcess = null;
        Process? restartedProcess = null;
        IReadOnlyDictionary<string, string>? editorEnvironment = null;

        try
        {
            var snapshot = environmentInspector.Inspect(projectPath);
            if (!snapshot.IsUnityProject)
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, "The specified path is not a valid Unity project.");

            if (!environmentInspector.HasConduitPackageSignal(snapshot.ProjectPath))
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, UnityProjectOfflinePreflight.MissingPackageDiagnostic);

            builder.AppendLine($"Project: {snapshot.ProjectPath}");
            using var restartLock = ProjectRestartLock.TryAcquire(projectPath);
            var log = restarts[projectPath] = new(restartLogPath, clock);
            var initialEditor = environmentInspector.TryReadProcessRuntime(snapshot.MatchedProcess?.ProcessId);
            if (restartLock == null)
            {
                builder.AppendLine("Another restart is already in progress.");
                return await WaitForRestartedEditorAsync(projectPath, log, null, restartLock, builder, ct);
            }
            var (responsive, dirtySceneResult) = await CheckRestartStateAsync(projectPath, initialEditor?.ProcessId, ct);
            if (dirtySceneResult is not null)
                return dirtySceneResult;
            var previousOwner = restartLock.OwnerOf(initialEditor);
            if (responsive && previousOwner == owner)
            {
                restartLock.Clear();
                builder.AppendLine("The Unity connection from the previous restart is responsive.");
                return ToolExecutionResult.Success("", builder.ToTrimmedString());
            }
            if (responsive)
                previousOwner = null;
            if (previousOwner != null)
            {
                log = ObserveEditor(snapshot, initialEditor);
                if (previousOwner != owner)
                    return await WaitForRestartedEditorAsync(projectPath, log, null, restartLock, builder, ct);
            }
            snapshot = environmentInspector.Inspect(snapshot.ProjectPath);

            var probe = await bridgeClient.ProbeAsync(snapshot.ProjectPath, snapshot.MatchedProcess?.ProcessId, ct);
            var handshake = probe.Handshake;
            var currentEditor = environmentInspector.TryReadProcessRuntime(snapshot.MatchedProcess?.ProcessId);
            if (currentEditor is { } current && (initialEditor is { } previous && previous != current
                || previousOwner != owner && !responsive && projectRegistry.GetOrAddProject(projectPath).SawPreviousEditor(current)))
            {
                log = ObserveEditor(snapshot, current);
                builder.AppendLine("The project already has a replacement Editor.");
                return await WaitForRestartedEditorAsync(projectPath, log, null, restartLock, builder, ct);
            }
            if (previousOwner == owner)
            {
                log.Sample();
                if (!log.IsQuiet)
                    return await WaitForRestartedEditorAsync(projectPath, log, null, restartLock, builder, ct, resumeOwn: true);
            }
            restartLock.Clear();
            editorProcess = environmentInspector.FindRestartProcess(snapshot, handshake);
            if (editorProcess != null)
            {
                builder.AppendLine($"Found running Unity editor: pid={editorProcess.Id}");
                editorEnvironment = UnityEditorLaunchEnvironment.TryReadProcessEnvironment(editorProcess.Id);
                if (await TryTerminateExistingEditorAsync(editorProcess, builder, ct) is { } terminationResult)
                    return terminationResult;
            }
            else if (handshake != null || snapshot.LockfileState == UnityProjectLockfileState.Locked)
            {
                builder.AppendLine("Conduit could not identify the running Editor process for this project. It did not launch another editor.");
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, builder.ToTrimmedString());
            }

            var editorPath = environmentInspector.ResolveUnityEditorPath(snapshot, editorProcess);
            if (string.IsNullOrWhiteSpace(editorPath))
            {
                builder.AppendLine("Could not locate a Unity editor executable for this project.");
                return ToolExecutionResult.NotConnected(projectPath, builder.ToTrimmedString());
            }

            var preservedBackupPaths = PreserveSceneBackups(snapshot.ProjectPath);
            if (preservedBackupPaths.Length > 0)
                builder.AppendLine($"Preserved {preservedBackupPaths.Length} scene backup(s) in Assets/_Recovery.");

            await projectRegistry.RememberEditorLogPathAsync(
                snapshot.ProjectPath,
                restartLogPath,
                processId: null,
                ct
            );
            if (Path.GetDirectoryName(restartLogPath) is { Length: > 0 } logDirectoryPath)
                Directory.CreateDirectory(logDirectoryPath);
            var platformProjectPath = ProjectPathNormalizer.ToPlatformPath(snapshot.ProjectPath);
            var startInfo = CreateLaunchStartInfo(
                editorPath,
                platformProjectPath,
                restartLogPath,
                editorArguments
            );
            if (OperatingSystem.IsLinux())
                UnityEditorLaunchEnvironment.ApplyRestartProcessEnvironment(startInfo, editorEnvironment);
            // apply caller state last so null entries can remove inherited editor and service variables.
            UnityEditorLaunchEnvironment.ApplyRestartEnvironmentOverrides(startInfo, environmentVariables);
            UnityEditorLaunchEnvironment.ApplyRestartUsageTracking(startInfo, restartStartedUtcTicks);

            var prelaunchSnapshot = environmentInspector.Inspect(snapshot.ProjectPath);
            if (prelaunchSnapshot.MatchedProcess != null
                || prelaunchSnapshot.LockfileState == UnityProjectLockfileState.Locked)
            {
                builder.AppendLine("Another Unity editor claimed the project before launch.");
                builder.AppendLine("Conduit did not launch a duplicate editor.");
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, builder.ToTrimmedString());
            }

            SystemdProcessIsolation.TryApply(startInfo);
            PrepareRestartLogPath(restartLogPath);
            log = restarts[projectPath] = new(restartLogPath, clock);
            restartedProcess = Process.Start(startInfo);

            if (restartedProcess == null)
            {
                builder.AppendLine("Failed to start the Unity editor process.");
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, builder.ToTrimmedString());
            }

            builder.AppendLine($"Started Unity editor: {editorPath}");
            return await WaitForRestartedEditorAsync(snapshot.ProjectPath, log, restartedProcess, restartLock, builder, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            builder.AppendLine("Restart canceled.");
            return ToolExecutionResult.Cancelled(builder.ToTrimmedString());
        }
        catch (Exception exception)
        {
            builder.AppendLine($"Restart encountered an exception: {exception.Message}");
            return ToolExecutionResult.NotConnected(projectPath, builder.ToTrimmedString());
        }
        finally
        {
            restarts.TryRemove(projectPath, out _);
            restartedProcess?.Dispose();
            editorProcess?.Dispose();
        }

        EditorLogProgress ObserveEditor(UnityProjectEnvironmentSnapshot snapshot, UnityEditorProcessRuntimeInfo? editor)
            => restarts[projectPath] = new(environmentInspector.ResolveEditorLogPath(snapshot) ?? restartLogPath, clock, editor?.StartedAtUtc);
    }

    async Task<ToolExecutionResult> WaitForRestartedEditorAsync(
        string projectPath,
        EditorLogProgress log,
        Process? restartedProcess,
        ProjectRestartLock? restartLock,
        StringBuilder builder,
        CancellationToken ct,
        bool resumeOwn = false
    )
    {
        bool own = restartedProcess != null || resumeOwn;
        UnityEditorProcessRuntimeInfo? editor = null;

        while (true)
        {
            log.Sample();
            if (restartLock == null && ProjectRestartLock.IsHeld(projectPath))
            {
                // the old Editor may still answer while its owner is shutting it down
                if (log.IsQuiet)
                    return Stalled();
                await Task.Delay(UnityToolTimeouts.RestartStartupPollInterval, clock, ct);
                continue;
            }
            var currentSnapshot = environmentInspector.Inspect(projectPath);
            if (editor == null && environmentInspector.TryReadProcessRuntime(currentSnapshot.MatchedProcess?.ProcessId) is { } runtime)
            {
                editor = runtime;
                if (restartLock != null && restartLock.OwnerOf(runtime) == null)
                    restartLock.Remember(runtime, own ? owner : Guid.Empty);
            }
            var pingExecution = await bridgeClient.ExecuteCommandAsync(
                projectPath,
                BridgeIdentifiers.CreateRequestId(),
                new() { CommandType = BridgeCommandTypes.Status },
                UnityToolTimeouts.StatusCommand,
                processIdHint: editor?.ProcessId,
                ct
            );

            var restartCompilationDiagnostics = environmentInspector.ReadLatestCompilationDiagnostics(log.Path);
            if (pingExecution.Result?.Outcome == ToolOutcome.Success)
            {
                restartLock?.Clear();
                if (pingExecution.Handshake is { } ready)
                    await projectRegistry.UpdateFromHandshakeAsync(ready, ct);
                builder.AppendLine("Unity connection became responsive.");
                AppendLatestCompilationDiagnostics(builder, restartCompilationDiagnostics);
                return ToolExecutionResult.Success(string.Empty, builder.ToTrimmedString());
            }

            if (restartedProcess != null && HasExited(restartedProcess)
                || editor is { } previous && environmentInspector.TryReadProcessRuntime(previous.ProcessId) != previous)
                return ToolExecutionResult.NotConnected(projectPath, RestartedProcessExitedDiagnostic);

            if (environmentInspector.TryReadSafeModeDiagnostic(currentSnapshot) is { } safeModeDiagnostic)
            {
                restartLock?.Clear();
                builder.AppendLine(safeModeDiagnostic);
                AppendLatestCompilationDiagnostics(builder, restartCompilationDiagnostics);
                return ToolExecutionResult.NotConnected(projectPath, builder.ToTrimmedString());
            }

            if (!string.IsNullOrWhiteSpace(restartCompilationDiagnostics.ErrorText))
            {
                restartLock?.Clear();
                AppendLatestCompilationDiagnostics(builder, restartCompilationDiagnostics);
                return new() { Outcome = ToolOutcome.CompileError, Diagnostic = builder.ToTrimmedString() };
            }

            log.Sample();
            if (log.IsQuiet)
                return Stalled();
            await Task.Delay(UnityToolTimeouts.RestartStartupPollInterval, clock, ct);
        }

        ToolExecutionResult Stalled()
        {
            var diagnostic = EditorLogProgress.Report(projectPath,
                $"{(own ? "Startup stalled." : "Another restart is stuck.")} {log.QuietReason}", log.Path);
            return own ? ToolExecutionResult.Timeout(EditorLogProgress.QuietPeriod, diagnostic)
                       : ToolExecutionResult.NotConnected(projectPath, diagnostic);
        }
    }

    internal string? DescribeRestart(string projectPath, bool includeTail)
    {
        if (!restarts.TryGetValue(projectPath, out var log))
        {
            if (!ProjectRestartLock.IsHeld(projectPath))
            {
                observedLocks.TryRemove(projectPath, out _);
                return null;
            }
            log = observedLocks.GetOrAdd(projectPath, path => new(environmentInspector.GetRestartLogPath(path), clock));
            log.Sample();
        }
        return EditorLogProgress.Report(projectPath, log.Describe(), log.Path, includeTail);
    }
}
