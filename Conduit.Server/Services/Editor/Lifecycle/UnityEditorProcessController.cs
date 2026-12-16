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
        CancellationToken ct,
        OperationTiming? timing = null,
        RestartTarget? confirmed = null,
        CancellationToken caller = default
    )
    {
        using var sample = timing;
        var detection = timing?.Measure("detection");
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
            if (restartLock == null)
            {
                detection?.Dispose();
                using var ready = timing?.Measure("readiness");
                builder.AppendLine("Another restart is already in progress.");
                return await WaitForRestartedEditorAsync(projectPath, log, null, null, builder, ct);
            }
            snapshot = environmentInspector.Inspect(snapshot.ProjectPath);
            var initialEditor = environmentInspector.TryReadProcessRuntime(snapshot.MatchedProcess?.ProcessId);
            var offline = !snapshot.HasEditorClaim && await bridgeClient.IsEditorOfflineAsync(snapshot.ProjectPath, ct);
            var (checkedSession, dirtySceneResult) = offline
                ? (null, null)
                : await CheckRestartStateAsync(projectPath, initialEditor?.ProcessId, ct);
            var responsive = checkedSession != null;
            if (timing != null)
                timing.Category = offline ? "offline" : "existing";
            if (dirtySceneResult is not null)
            {
                detection?.Dispose();
                return dirtySceneResult;
            }
            var previousOwner = restartLock.OwnerOf(initialEditor);
            // a project-matched process is already identified even if the status request timed out.
            var handshake = checkedSession;
            if (handshake == null && !bridgeClient.TryGetLiveHandshake(projectPath, out handshake) && initialEditor == null && !offline)
                handshake = (await bridgeClient.ProbeAsync(projectPath, null, ct)).Handshake;
            snapshot = environmentInspector.Inspect(snapshot.ProjectPath);
            var currentEditor = environmentInspector.TryReadProcessRuntime(snapshot.MatchedProcess?.ProcessId);
            var editorChanged = currentEditor != initialEditor;
            detection?.Dispose();
            // never terminate a newly discovered process that skipped the dirty-scene check
            if (offline && (handshake != null || snapshot.HasEditorClaim))
            {
                using var ready = timing?.Measure("readiness");
                return await WaitForRestartedEditorAsync(projectPath, log, null, restartLock, builder, ct);
            }
            if (currentEditor is { } current && (editorChanged || !responsive &&
                (previousOwner.HasValue || projectRegistry.GetOrAddProject(projectPath).SawPreviousEditor(current)
                 || confirmed.HasValue)))
            {
                var editorLogPath = environmentInspector.ResolveEditorLogPath(snapshot) ?? restartLogPath;
                log = restarts[projectPath] = new(editorLogPath, clock, current.StartedAtUtc);
                log.Sample();
                if (editorChanged || !log.IsQuiet || confirmed is { } prior && prior.Editor != current)
                {
                    using var ready = timing?.Measure("readiness");
                    builder.AppendLine($"Waiting for the replacement Unity Editor (pid={current.ProcessId}) to respond.");
                    return await WaitForRestartedEditorAsync(projectPath, log, null, restartLock, builder, ct,
                        resumeOwn: !editorChanged && previousOwner == owner);
                }
                var stalled = new RestartTarget(current, environmentInspector.GetEditorLogSnapshot(log.Path));
                if (confirmed != stalled)
                {
                    restartLock.Remember(current, previousOwner ?? Guid.Empty);
                    return StalledPrompt(projectPath, log, stalled);
                }
                builder.AppendLine($"Replacing the unresponsive Unity Editor (pid={current.ProcessId}). {log.QuietReason}");
            }
            editorProcess = environmentInspector.FindRestartProcess(snapshot, handshake);
            if (editorProcess != null)
            {
                if (environmentInspector.TryReadProcessRuntime(editorProcess.Id) is not { } actual
                    || currentEditor.HasValue && currentEditor != actual
                    || checkedSession != null && !ProcessInspection.MatchesReportedId(actual.ProcessId, checkedSession.EditorProcessId))
                    return ToolExecutionResult.NotConnected(projectPath, "The Unity Editor changed during the restart check.");
                if (responsive && confirmed != new RestartTarget(actual))
                {
                    restartLock.Clear();
                    return new()
                    {
                        Outcome = ToolOutcome.Success,
                        ReturnValue = $"The Unity Editor is responsive (pid={actual.ProcessId}). For code changes, use unity.refresh_asset_database.\n"
                                      + RepeatInstruction,
                        RestartPrompt = new(new(actual)),
                    };
                }
                if (confirmed is { } approval && (approval.Editor != actual ||
                    !responsive && (approval.StalledLog == null || approval.StalledLog != environmentInspector.GetEditorLogSnapshot(log.Path))))
                    return ToolExecutionResult.NotConnected(projectPath, "The Unity Editor changed or resumed startup. It was not stopped.");

                builder.AppendLine($"Found running Unity editor: pid={editorProcess.Id}");
                editorEnvironment = UnityEditorLaunchEnvironment.TryReadProcessEnvironment(editorProcess.Id);
                caller.ThrowIfCancellationRequested();
                ct.ThrowIfCancellationRequested();
                restartLock.Clear();
                using var shutdown = timing?.Measure("shutdown");
                if (await TryTerminateExistingEditorAsync(projectPath, editorProcess, actual, checkedSession, builder, ct) is { } terminationResult)
                    return terminationResult;
            }
            else if (responsive || handshake != null || snapshot.HasEditorClaim)
            {
                builder.AppendLine("Conduit could not identify the running Editor process for this project. It did not launch another editor.");
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, builder.ToTrimmedString());
            }
            else
                restartLock.Clear();

            var launch = timing?.Measure("launch");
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
            if (prelaunchSnapshot.HasEditorClaim || bridgeClient.TryGetLiveHandshake(projectPath, out var live)
                && live?.SessionInstanceId != handshake?.SessionInstanceId)
            {
                builder.AppendLine("Another Unity editor claimed the project before launch.");
                builder.AppendLine("Conduit did not launch a duplicate editor.");
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, builder.ToTrimmedString());
            }

            ct.ThrowIfCancellationRequested();
            SystemdProcessIsolation.TryApply(startInfo);
            PrepareRestartLogPath(restartLogPath);
            log = restarts[projectPath] = new(restartLogPath, clock);
            restartedProcess = Process.Start(startInfo);
            launch?.Dispose();

            if (restartedProcess == null)
            {
                builder.AppendLine("Failed to start the Unity editor process.");
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, builder.ToTrimmedString());
            }

            builder.AppendLine($"Started Unity editor: {editorPath}");
            using var readiness = timing?.Measure("readiness");
            return await WaitForRestartedEditorAsync(snapshot.ProjectPath, log, restartedProcess, restartLock, builder, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || caller.IsCancellationRequested)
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
                    return Stalled("Another Conduit process holds the restart lock for this project. This call did not start an Editor.");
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
            if (log.IsQuiet && editor is { } stalled && restartLock != null)
                return StalledPrompt(projectPath, log, new(stalled, environmentInspector.GetEditorLogSnapshot(log.Path)));
            if (log.IsQuiet)
                return Stalled(own ? "The Unity Editor did not respond after launch."
                    : editor is { } observed ? $"The existing Unity Editor (pid={observed.ProcessId}) did not respond. Call unity.restart again to replace it."
                    : "No Unity Editor responded after the restart. Call unity.restart again to retry.");
            await Task.Delay(UnityToolTimeouts.RestartStartupPollInterval, clock, ct);
        }

        ToolExecutionResult Stalled(string reason)
        {
            var diagnostic = EditorLogProgress.Report(projectPath, $"{reason} {log.QuietReason}", log.Path);
            return own ? ToolExecutionResult.Timeout(EditorLogProgress.QuietPeriod, diagnostic)
                       : ToolExecutionResult.NotConnected(projectPath, diagnostic);
        }
    }

    static string RepeatInstruction =>
        $"To restart this Editor, repeat unity.restart with the same arguments within {RestartConfirmations.Window.TotalSeconds:0} seconds.";

    static ToolExecutionResult StalledPrompt(string projectPath, EditorLogProgress log, RestartTarget stalled) =>
        new()
        {
            Outcome = ToolOutcome.NotConnected,
            Diagnostic = EditorLogProgress.Report(projectPath,
                $"Unity Editor startup stalled (pid={stalled.Editor.ProcessId}). {log.QuietReason} {RepeatInstruction}", log.Path),
            RestartPrompt = new(stalled),
        };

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
