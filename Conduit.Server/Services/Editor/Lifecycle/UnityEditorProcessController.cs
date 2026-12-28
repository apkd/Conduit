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
    readonly ConcurrentDictionary<string, EditorLogProgress> restarts = new(ProjectPathComparer.Instance);
    readonly ConcurrentDictionary<string, EditorLogProgress> observedLocks = new(ProjectPathComparer.Instance);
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
        string? blocker = null;
        IReadOnlyDictionary<string, string>? editorEnvironment = null;

        try
        {
            var snapshot = environmentInspector.Inspect(projectPath);
            if (!snapshot.IsUnityProject)
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, "The specified path is not a valid Unity project.");

            // unity answers a broken manifest with a dialog that blocks startup
            if (UnityProjectPackageProbe.ReadManifestError(snapshot.ProjectPath) is { } manifestError)
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, manifestError);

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
                // the old Editor can still answer during shutdown. read the launch
                // identity only after its owner releases the cross-process lock.
                while (true)
                {
                    using var handoff = ProjectRestartLock.TryAcquire(projectPath);
                    if (handoff != null)
                        return await WaitForRestartedEditorAsync(projectPath, log, null, handoff, builder, ct);
                    log.Sample();
                    if (log.IsQuiet)
                        return ToolExecutionResult.NotConnected(projectPath, EditorLogProgress.Report(projectPath,
                            $"Another MCP server is restarting this project. This call did not start an Editor. {log.QuietReason}", log.Path));
                    await Task.Delay(UnityToolTimeouts.RestartStartupPollInterval, clock, ct);
                }
            }
            if (await InspectLaunchAsync(projectPath, restartLock, ct) is not { } inspected)
                return DrainFailed(projectPath);
            snapshot = inspected;
            var differentLaunch = restartLock.LaunchId != Guid.Empty && !UnityEditorLaunch.Matches(snapshot.MatchedProcess, restartLock.LaunchId);
            if (snapshot.MatchedProcess == null && restartLock.Launcher is { } launcher
                && environmentInspector.TryReadProcessRuntime(launcher.ProcessId) == launcher)
            {
                detection?.Dispose();
                using var ready = timing?.Measure("readiness");
                builder.AppendLine("Waiting for the previous Unity launch to start the Editor.");
                return await WaitForRestartedEditorAsync(projectPath, log, null, restartLock, builder, ct);
            }
            var initialEditor = TrackEditor(snapshot, restartLock.LaunchId);
            var offline = !snapshot.HasEditorClaim && await bridgeClient.IsEditorOfflineAsync(snapshot.ProjectPath, ct);
            var (checkedSession, status, dirtySceneResult, notes) = offline
                ? (null, null, null, null)
                : await CheckRestartStateAsync(projectPath, initialEditor?.ProcessId, ct);
            var responsive = checkedSession != null;
            if (responsive)
                restartLock.Clear(); // its startup is over
            else if (environmentInspector.TryReadStartupDiagnostic(snapshot) == UnityProjectEnvironmentProbe.TermsDiagnostic)
                return ToolExecutionResult.NotConnected(projectPath, UnityProjectEnvironmentProbe.TermsDiagnostic);
            if (timing != null)
                timing.Category = offline ? "offline" : "existing";
            if (dirtySceneResult is not null)
            {
                detection?.Dispose();
                return dirtySceneResult;
            }
            // a project-matched process is already identified even if the status request timed out.
            var handshake = checkedSession;
            if (handshake == null && !bridgeClient.TryGetLiveHandshake(projectPath, out handshake) && initialEditor == null && !offline)
                handshake = (await bridgeClient.ProbeAsync(projectPath, null, ct)).Handshake;
            snapshot = environmentInspector.Inspect(snapshot.ProjectPath);
            var currentEditor = TrackEditor(snapshot, restartLock.LaunchId);
            var editorChanged = currentEditor != initialEditor;
            detection?.Dispose();
            // never terminate a newly discovered process that skipped the dirty-scene check
            if (offline && (handshake != null || snapshot.HasEditorClaim))
            {
                using var ready = timing?.Measure("readiness");
                return await WaitForRestartedEditorAsync(projectPath, log, null, restartLock, builder, ct);
            }
            if (currentEditor is { } current && (editorChanged || !responsive &&
                (restartLock.HasPendingStartup || differentLaunch
                 || projectRegistry.GetOrAddProject(projectPath).SawPreviousEditor(current)
                 || confirmed?.StalledLog != null)))
            {
                var editorLogPath = environmentInspector.ResolveEditorLogPath(snapshot) ?? restartLogPath;
                log = restarts[projectPath] = new(editorLogPath, clock, current.StartedAtUtc);
                log.Sample();
                if (!editorChanged && restartLock.PendingEditor == current && restartLock.ReplacementAnnounced)
                    blocker = FindStartupBlocker(snapshot, log);
                if (blocker != null)
                    builder.AppendLine($"Closing the Unity Editor (pid={current.ProcessId}) that stopped at {blocker}.");
                else if (editorChanged || !log.IsQuiet || confirmed is { } prior && prior.Editor != current)
                {
                    using var ready = timing?.Measure("readiness");
                    builder.AppendLine($"Waiting for the replacement Unity Editor (pid={current.ProcessId}) to respond.");
                    restartLock.Remember(current);
                    return await WaitForRestartedEditorAsync(projectPath, log, null, restartLock, builder, ct);
                }
                else
                {
                    var stalled = new RestartTarget(current, environmentInspector.GetEditorLogSnapshot(log.Path));
                    if (confirmed != stalled)
                    {
                        restartLock.Remember(current);
                        return StalledPrompt(builder, log, stalled);
                    }
                    builder.AppendLine($"Replacing the unresponsive Unity Editor (pid={current.ProcessId}). {log.QuietReason}");
                }
            }
            editorProcess = environmentInspector.FindRestartProcess(snapshot, handshake);
            // find the next Editor before stopping this one
            if (!environmentInspector.TryResolveUnityEditorPath(snapshot, editorProcess, out var editorPath, out var pathDiagnostic))
                return ToolExecutionResult.NotConnected(projectPath, pathDiagnostic);
            if (editorProcess != null)
            {
                if (environmentInspector.TryReadProcessRuntime(editorProcess.Id) is not { } actual
                    || currentEditor.HasValue && currentEditor != actual
                    || handshake != null && !ProcessInspection.MatchesReportedId(actual.ProcessId, handshake.EditorProcessId))
                    return ToolExecutionResult.NotConnected(projectPath, "The Unity Editor changed during the restart check.");
                var accepted = confirmed is { } warning && warning.Covers(actual, responsive);
                if (responsive && !accepted)
                    return ResponsivePrompt(actual, status, notes);
                // an unanswered request means a busy main thread more often than a hang
                if (!responsive && !accepted && blocker == null && confirmed is not { StalledLog: not null })
                    return UnresponsivePrompt(projectPath, actual, environmentInspector.ResolveEditorLogPath(snapshot) ?? restartLogPath, notes);
                if (confirmed is { StalledLog: { } stalledLog } approval
                    && (approval.Editor != actual || stalledLog != environmentInspector.GetEditorLogSnapshot(log.Path)))
                    return ToolExecutionResult.NotConnected(projectPath, "The Unity Editor changed or resumed startup. It was not stopped.");

                builder.AppendLine($"Found running Unity Editor: pid={editorProcess.Id}");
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
                builder.AppendLine("MCP could not identify the running Editor of this project. It did not start another one.");
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, builder.ToTrimmedString());
            }
            else
                restartLock.Clear();

            if (!differentLaunch && !await UnityEditorLaunch.DrainAsync(projectPath, restartLock.LaunchId, ct))
                return DrainFailed(projectPath);

            var launch = timing?.Measure("launch");
            EditorSceneRecovery.Run(snapshot.ProjectPath, builder);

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
                // unity then updates obsolete API calls without a dialog. it would also convert the project of another version.
                UnityEditorPathResolver.HasVersion(editorPath, snapshot.EditorVersion) ? ["-skipUpgradeDialogs", .. editorArguments ?? []] : editorArguments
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
                builder.AppendLine("Another Unity Editor opened the project first. This call did not start an Editor.");
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, builder.ToTrimmedString());
            }

            ct.ThrowIfCancellationRequested();
            var launchId = OperatingSystem.IsLinux() ? Guid.NewGuid() : Guid.Empty;
            if (launchId != Guid.Empty)
                UnityEditorLaunch.Tag(startInfo, launchId);
            SystemdProcessIsolation.TryApply(startInfo);
            PrepareRestartLogPath(restartLogPath);
            log = restarts[projectPath] = new(restartLogPath, clock);
            PrepareLibrary(platformProjectPath, restartLock, builder);
            restartLock.BeginLaunch(launchId, null);
            restartedProcess = Process.Start(startInfo);
            launch?.Dispose();

            if (restartedProcess == null)
            {
                builder.AppendLine("Failed to start the Unity Editor process.");
                return ToolExecutionResult.NotConnected(snapshot.ProjectPath, builder.ToTrimmedString());
            }

            restartLock.BeginLaunch(launchId, environmentInspector.TryReadProcessRuntime(restartedProcess.Id));
            builder.AppendLine($"Started Unity Editor: {editorPath}");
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

    async Task<UnityProjectEnvironmentSnapshot?> InspectLaunchAsync(string projectPath, ProjectRestartLock restartLock, CancellationToken ct)
    {
        var launchId = restartLock.LaunchId;
        var snapshot = environmentInspector.Inspect(projectPath);
        if (launchId == Guid.Empty || UnityEditorLaunch.Matches(snapshot.MatchedProcess, launchId))
            return snapshot;

        // a fork can inherit the lockfile. check it again after draining. the
        // actual Editor may also have become visible since the first scan.
        var (drained, wrapper) = await UnityEditorLaunch.RecoverAsync(projectPath, launchId, ct);
        if (wrapper != null && restartLock.HasPendingStartup && restartLock.PendingEditor == null
            && environmentInspector.TryReadProcessRuntime(wrapper) is { } launcher)
            restartLock.BeginLaunch(launchId, launcher);
        snapshot = environmentInspector.Inspect(projectPath);
        return drained || UnityEditorLaunch.Matches(snapshot.MatchedProcess, launchId) ? snapshot : null;
    }

    UnityEditorProcessRuntimeInfo? TrackEditor(UnityProjectEnvironmentSnapshot snapshot, Guid launchId)
    {
        var editor = environmentInspector.TryReadProcessRuntime(snapshot.MatchedProcess?.ProcessId);
        if (editor is { } runtime && UnityEditorLaunch.Matches(snapshot.MatchedProcess, launchId))
            _ = UnityEditorLaunch.WatchExitAsync(snapshot.ProjectPath, launchId, runtime);
        return editor;
    }

    static ToolExecutionResult DrainFailed(string projectPath) =>
        ToolExecutionResult.NotConnected(projectPath,
            "MCP could not verify that the previous Unity process stopped. It did not start another Editor.");

    async Task<ToolExecutionResult> WaitForRestartedEditorAsync(
        string projectPath,
        EditorLogProgress log,
        Process? restartedProcess,
        ProjectRestartLock restartLock,
        StringBuilder builder,
        CancellationToken ct
    )
    {
        var launched = restartedProcess != null;
        var launchId = restartLock.LaunchId;
        UnityEditorProcessRuntimeInfo? editor = null;
        var dialogs = new UnityDialogs(() => editor?.ProcessId);

        while (true)
        {
            log.Sample();
            if (await InspectLaunchAsync(projectPath, restartLock, ct) is not { } currentSnapshot)
                return DrainFailed(projectPath);
            if (TrackEditor(currentSnapshot, launchId) is { } runtime && editor != runtime)
            {
                launched &= editor == null && (launchId == Guid.Empty || UnityEditorLaunch.Matches(currentSnapshot.MatchedProcess, launchId));
                if (!launched)
                {
                    // a real replacement has its own startup clock
                    var path = environmentInspector.ResolveEditorLogPath(currentSnapshot) ?? log.Path;
                    log = restarts[projectPath] = new(path, clock, runtime.StartedAtUtc);
                }
                editor = runtime;
                restartLock.Remember(runtime);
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
                // a warm Editor may have started and answered during the first connection attempt
                if (editor == null && launchId != Guid.Empty)
                    TrackEditor(environmentInspector.Inspect(projectPath), launchId);
                restartLock.Clear();
                if (pingExecution.Handshake is { } ready)
                    await projectRegistry.UpdateFromHandshakeAsync(ready, ct);
                builder.AppendLine("Unity connection became responsive.");
                AppendEvents();
                AppendLatestCompilationDiagnostics(builder, restartCompilationDiagnostics);
                return ToolExecutionResult.Success(string.Empty, builder.ToTrimmedString());
            }

            // once Unity is visible the launcher no longer determines liveness
            var exited = (restartLock.PendingEditor ?? restartLock.Launcher) is { } process
                ? environmentInspector.TryReadProcessRuntime(process.ProcessId) != process
                : launched ? HasExited(restartedProcess) : !currentSnapshot.HasEditorClaim;
            if (exited)
            {
                var latest = environmentInspector.Inspect(projectPath);
                if (environmentInspector.TryReadProcessRuntime(latest.MatchedProcess?.ProcessId) != null)
                    continue;

                if (!await UnityEditorLaunch.DrainAsync(projectPath, launchId, ct))
                    return DrainFailed(projectPath);
                restartLock.Clear();
                builder.AppendLine(launched ? RestartedProcessExitedDiagnostic
                    : "The Unity Editor is no longer running. Call `restart` again.");
                AppendEvents();
                if (log.ReadCrash() is { } crash)
                {
                    builder.AppendLine(crash);
                    if (launched)
                        builder.AppendLine("If the crash looks unrelated to the project, call `restart` again.");
                }
                return ToolExecutionResult.NotConnected(projectPath, builder.ToTrimmedString());
            }

            // unity loads no scripts until someone answers these windows
            var startupDiagnostic = environmentInspector.TryReadStartupDiagnostic(currentSnapshot);
            if (startupDiagnostic == UnityProjectEnvironmentProbe.TermsDiagnostic)
            {
                AppendEvents();
                builder.AppendLine(startupDiagnostic);
                return ToolExecutionResult.NotConnected(projectPath, builder.ToTrimmedString());
            }

            var failedCompilation = !string.IsNullOrWhiteSpace(restartCompilationDiagnostics.ErrorText)
                                    && (startupDiagnostic != null || !restartCompilationDiagnostics.HasUpgradableErrors || log.FinishedLoading());
            if (startupDiagnostic != null || failedCompilation)
            {
                AppendEvents();
                if (startupDiagnostic != null)
                    builder.AppendLine(startupDiagnostic);
                AppendLatestCompilationDiagnostics(builder, restartCompilationDiagnostics);
                builder.AppendLine().AppendLine("Fix the errors, then call `restart`. It closes this Editor, which cannot finish starting.");
                restartLock.AnnounceReplacement();
                return failedCompilation
                    ? new() { Outcome = ToolOutcome.CompileError, Diagnostic = builder.ToTrimmedString() }
                    : ToolExecutionResult.NotConnected(projectPath, builder.ToTrimmedString());
            }

            // unity shows a dialog here and never starts
            if (log.ReadPackageError() is { } packageError)
            {
                AppendEvents();
                builder.AppendLine(packageError);
                builder.AppendLine("Fix `Packages/manifest.json`, then call `restart`. It closes this Editor, which cannot finish starting.");
                restartLock.AnnounceReplacement();
                return ToolExecutionResult.NotConnected(projectPath, builder.ToTrimmedString());
            }

            if (dialogs.Answer() && dialogs.Stuck)
            {
                AppendEvents();
                builder.AppendLine("Call `restart` again to close this Editor.");
                restartLock.AnnounceReplacement();
                return ToolExecutionResult.NotConnected(projectPath, builder.ToTrimmedString());
            }

            log.Sample();
            if (log.IsQuiet && editor is { } stalled)
                return StalledPrompt(builder, log, new(stalled, environmentInspector.GetEditorLogSnapshot(log.Path)));
            if (log.IsQuiet)
                return Stalled(launched ? "The Unity Editor did not respond after launch."
                    : "No Unity Editor responded after the restart. Call `restart` again.");
            await Task.Delay(UnityToolTimeouts.RestartStartupPollInterval, clock, ct);
        }

        ToolExecutionResult Stalled(string reason)
        {
            var diagnostic = EditorLogProgress.Report(builder, $"{reason} {log.QuietReason}", log.Path);
            return launched ? ToolExecutionResult.Timeout(EditorLogProgress.QuietPeriod, diagnostic)
                       : ToolExecutionResult.NotConnected(projectPath, diagnostic);
        }

        void AppendEvents()
        {
            if (dialogs.Report is { } report)
                builder.AppendLine(report);
            if (log.ReadUpdatedScripts() is { Length: > 0 } scripts)
                builder.AppendLine($"Unity replaced obsolete API calls in these files:\n- {string.Join("\n- ", scripts)}");
        }
    }

    static string RepeatInstruction =>
        $"To restart this Editor, repeat `restart` with the same arguments within {RestartConfirmations.Window.TotalSeconds:0} seconds.";

    /// <summary>Finds what a starting Editor waits for that only the user could answer in its window.</summary>
    string? FindStartupBlocker(UnityProjectEnvironmentSnapshot snapshot, EditorLogProgress log)
        => log.ReadPackageError() != null ? "a package error"
            : environmentInspector.TryReadStartupDiagnostic(snapshot) == UnityProjectEnvironmentProbe.SafeModeDiagnostic ? "compile errors"
            : log.FinishedLoading() ? null // the user may have worked in it since
            : !string.IsNullOrWhiteSpace(environmentInspector.ReadLatestCompilationDiagnostics(log.Path).ErrorText) ? "compile errors"
            : UnityDialogs.Find(snapshot.MatchedProcess?.ProcessId).Any() ? "a dialog" : null;

    static ToolExecutionResult StalledPrompt(StringBuilder progress, EditorLogProgress log, RestartTarget stalled) =>
        new()
        {
            Outcome = ToolOutcome.NotConnected,
            Diagnostic = EditorLogProgress.Report(progress,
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
