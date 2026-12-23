using System;
using Microsoft.Extensions.Logging;
using CT = System.Threading.CancellationToken;

namespace Conduit;

public sealed partial class UnityProjectOperations
{
    async Task<ToolExecutionResult> EnqueueAsync(string projectPath, BridgeCommand command, CT ct)
    {
        var normalizedProjectPath = BridgeTarget.Normalize(projectPath);
        var player = PlayerSelector.TryParse(normalizedProjectPath, out _);
        var editor = player ? null : projectRegistry.GetOrAddProject(normalizedProjectPath);
        var kind = BridgeCommandKinds.Parse(command.CommandType);
        bool import = !player && BridgeCommandKinds.IsAssetImport(kind);
        var timeout = UnityToolTimeouts.ForCommand(kind);
        if (clientWaits?.ReplyAfter < timeout)
            timeout = clientWaits.ReplyAfter;
        string? hangingScript = null;
        if (clientWaits != null && (import || !player && BridgeCommandKinds.IsTest(kind)))
            return await clientWaits.RunAsync(
                new(normalizedProjectPath, command.CommandType, command.TestFilter ?? command.Target, command.IncludeTestNames == true),
                Submit, Describe, ct, cancelWork: true);
        // the queue bounds the admission of an import, and import recovery bounds inactivity after dispatch
        if (import || longSnippets != null && kind == BridgeCommandKind.ExecuteCode)
            return await Submit(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var result = await Submit(timeoutCts.Token);
        if (ct.IsCancellationRequested || !timeoutCts.IsCancellationRequested || result.Outcome != ToolOutcome.Cancelled)
            return result;

        var diagnostic = kind switch
        {
            BridgeCommandKind.DiscardScenes => $"Unity did not confirm the discard within {ConduitText.FormatDuration(timeout)}. It may still run. Check `status` before you try again.",
            BridgeCommandKind.Record when command.Args is ["action=start" or "action=stop", ..] =>
                $"Unity did not confirm the recording command within {ConduitText.FormatDuration(timeout)}. Check `action=status` before you try again.",
            _ when environmentInspector.ReadReloadDuration(normalizedProjectPath) is { } reload =>
                $"{DescribeReload(reload)} `{command.CommandType}` waited {ConduitText.FormatDuration(timeout)} for it. Try again, or check the Editor.",
            _ => $"Unity did not finish `{command.CommandType}` within {ConduitText.FormatDuration(timeout)}.",
        };
        return ToolExecutionResult.Timeout(timeout, $"{diagnostic} {hangingScript}".TrimEnd());

        async Task<ToolExecutionResult> Submit(CT token)
        {
            using var abandoned = CancellationTokenSource.CreateLinkedTokenSource(token);
            var work = queues.EnqueueAsync(normalizedProjectPath, editor, command, abandoned.Token,
                () => new(loggerFactory.CreateLogger<ProjectCommandQueue>(), ExecuteQueuedCommandAsync, applicationLifetime.ApplicationStopping),
                dispatchTimeout: import && clientWaits == null ? UnityToolTimeouts.ForCommand(kind) : null,
                timing: StartTiming(command.CommandType));
            var dialogs = CreateDialogResponder(normalizedProjectPath);
            if (!player)
            {
                using var watch = new CancellationTokenSource();
                var blocked = WatchScriptsAsync(watch.Token);
                var responsive = await dialogs.AnswerWhileAsync(Task.WhenAny(work, blocked));
                await watch.CancelAsync();
                if (!work.IsCompleted)
                {
                    abandoned.Cancel();
                    return responsive
                        ? ToolExecutionResult.Timeout(timeout, $"MCP cancelled this `{command.CommandType}` call. {hangingScript}")
                        : ToolExecutionResult.NotConnected(normalizedProjectPath, $"{dialogs.Report} Call `restart` to close the Editor.");
                }
            }
            var result = await work;
            if (!player && ReportDialogs(dialogs, normalizedProjectPath) is { } report)
                result.Diagnostic = $"{report}\n{result.Diagnostic}".Trim();
            if (!player && bridgeClient.TryGetLiveHandshake(normalizedProjectPath, out var handshake)
                && UncompiledScripts.Explain(normalizedProjectPath, kind, result, handshake!.ScriptsLoadedUtc) is { } hint)
                result.Diagnostic = $"{result.Diagnostic}\n\n{hint}".Trim();
            return result;
        }

        async Task WatchScriptsAsync(CT token)
        {
            do
            {
                await Task.Delay(TimeSpan.FromSeconds(10), timeProvider, token);
                hangingScript = await DescribeHangingScriptAsync(normalizedProjectPath, token);
            }
            // the first frame of Play Mode and a test can take longer on purpose
            while (hangingScript == null || BridgeCommandKinds.IsTest(kind) || kind == BridgeCommandKind.PlayMode);
        }

        string Describe()
        {
            var (running, path) = editor!.InspectWait(command);
            var progress = EditorLogProgress.Report(normalizedProjectPath, $"{(running ? "Waiting for Unity" : "Queued")}: {command.CommandType}", path);
            return $"{hangingScript}\n{progress}".TrimStart();
        }
    }

    // the bridge introduces Unity even while a dialog blocks its main thread, but not before Unity has loaded the package
    UnityDialogs CreateDialogResponder(string projectPath)
        => new(() => bridgeClient.TryGetLiveHandshake(projectPath, out var handshake)
            ? handshake!.EditorProcessId
            : environmentInspector.Inspect(projectPath).MatchedProcess?.ProcessId);

    string? ReportDialogs(UnityDialogs dialogs, string projectPath)
    {
        // without the bridge, a command fails before the first regular check for dialogs
        if (!bridgeClient.TryGetLiveHandshake(projectPath, out _))
            dialogs.Answer();
        return dialogs.Report;
    }

    /*
     * Commands can trust the cached bridge only while it is live. Otherwise fall back
     * to the normal preflight path so failure diagnostics stay accurate.
     */
    async Task<ToolExecutionResult?> TryPrepareProjectAsync(string normalizedProjectPath, ProjectSession session, string commandType, CT ct)
    {
        if (!bridgeClient.TryGetLiveHandshake(normalizedProjectPath, out _))
            await WaitForReloadAsync(normalizedProjectPath, ct);

        if (TrySkipOfflinePreflight(session, normalizedProjectPath, out var cachedHandshake))
        {
            if (cachedHandshake is not null)
                await UpdateProjectRegistryAsync(normalizedProjectPath, cachedHandshake, ct);

            return null;
        }

        var preflight = await UnityProjectOfflinePreflight.ExecuteAsync(
            normalizedProjectPath,
            environmentInspector,
            projectRegistry,
            bridgeClient,
            UnityToolTimeouts.StatusWithoutKnownProcess,
            ct
        );

        if (preflight.IsBlocked)
            return ToolExecutionResult.NotConnected(
                normalizedProjectPath,
                environmentInspector.ReadReloadDuration(normalizedProjectPath) is { } reload
                    ? DescribeReload(reload)
                    : FormatBlockedDiagnosticForCommand(commandType, preflight.Diagnostic)
            );

        await UpdateProjectRegistryAsync(normalizedProjectPath, preflight.ProbeExecution?.Handshake, ct);
        return null;
    }

    // a reload closes the bridge. an error would only invite the caller to restart a healthy Editor.
    async Task WaitForReloadAsync(string projectPath, CT ct)
    {
        while (environmentInspector.ReadReloadDuration(projectPath) < UnityToolTimeouts.ScriptReload)
            await Task.Delay(UnityToolTimeouts.ReconnectPollInterval, ct);
    }

    static string DescribeReload(TimeSpan duration) => $"Unity has been reloading scripts for {duration.TotalSeconds:0} seconds.";

    async Task<ToolExecutionResult> ExecuteQueuedCommandAsync(QueuedProjectCommand queuedCommand, CT ct)
    {
        var session = queuedCommand.Session;
        var target = session.ProjectPath;
        var requestId = session.StartCommand(queuedCommand.Command);
        using var timing = queuedCommand.Timing;
        timing?.Dispatched(requestId);
        try
        {
            var player = PlayerSelector.TryParse(target, out var selector);
            // each attempt compiles again, because Unity reloaded before it received the command.
            const int maximumAttempts = 4;
            for (var attempt = 1; attempt <= maximumAttempts; attempt++)
            {
                var command = queuedCommand.Command;
                // Unity remembers the outcome of an ID, so a command that it did not start needs a new one.
                var attemptId = attempt == 1 ? requestId : $"{requestId}-{attempt}";
                string? expectedSessionId = null;
                string? warning = null;
                using (var preparation = CancellationTokenSource.CreateLinkedTokenSource(ct, queuedCommand.RequestCancellation))
                {
                    using var prepare = timing?.Measure("prepare");
                    var token = preparation.Token;
                    if (!player && await TryPrepareProjectAsync(target, session, command.CommandType, token) is { } blocked)
                        return blocked;
                    if (player && BridgeCommandKinds.IsProfiler(BridgeCommandKinds.Parse(command.CommandType)))
                        return await ExecutePlayerProfilerAsync(target, command, ct);

                    if (command.CommandType is BridgeCommandTypes.ExecuteCode or BridgeCommandTypes.Detour)
                    {
                        var prepared = await CompileCommandAsync(target, command, token, timing);
                        if (prepared.Failure is { } failure)
                        {
                            if (!player && attempt < maximumAttempts && failure.Outcome == ToolOutcome.NotConnected)
                                continue;
                            return ResolveCompilationFailure(target, failure);
                        }
                        command = prepared.Command!;
                        queuedCommand.Command.DisplayName = command.DisplayName;
                        warning = prepared.Warning;
                        expectedSessionId = prepared.SessionInstanceId;
                    }

                    if (player)
                    {
                        var resolution = await playerDiscovery.ResolveAsync(selector, token);
                        if (resolution.Endpoint is not { } endpoint)
                            return ToolExecutionResult.NotConnected(target, resolution.Diagnostic);
                        if (expectedSessionId is not null && endpoint.SessionInstanceId != expectedSessionId)
                            continue;
                        if (command.Artifacts.Length > 0)
                            command.Artifacts = PlayerArtifactStore.Materialize(endpoint, command.Artifacts);
                    }
                    token.ThrowIfCancellationRequested();
                }

                // one MCP wait issues many short observations, none of which should drain the Editor log.
                var poll = command is { CommandType: BridgeCommandTypes.RecordSession, Args: ["action=poll"] };
                command.TrackUsage = !poll || command.Target == null;
                command.IncludeBackgroundLogs = !poll;
                var result = player
                    ? await ExecutePlayerCommandAsync(queuedCommand, attemptId, command, expectedSessionId, ct)
                    : await ExecuteEditorCommandAsync(queuedCommand, attemptId, command, expectedSessionId, ct);
                if (result is null)
                    continue;
                if (!string.IsNullOrWhiteSpace(warning) && result.Outcome is ToolOutcome.Success or ToolOutcome.Exception)
                    result.Diagnostic = $"{warning}\n{result.Diagnostic}".TrimEnd();
                return result;
            }
            return ToolExecutionResult.NotConnected(target, "Unity reloaded repeatedly before the command could be sent.");
        }
        finally
        {
            session.FinishCommand(requestId);
        }
    }

    async Task<ToolExecutionResult?> ExecuteEditorCommandAsync(
        QueuedProjectCommand queuedCommand, string requestId, BridgeCommand command, string? expectedSessionId, CT ct)
    {
        var session = queuedCommand.Session;
        var path = session.ProjectPath;
        var kind = BridgeCommandKinds.Parse(command.CommandType);
        var timeout = UnityToolTimeouts.ForCommand(kind);
        if (BridgeCommandKinds.IsAssetImport(kind))
        {
            // After dispatch a refresh owns the barrier, even if its caller cancels or receives early diagnostics.
            var refresh = kind == BridgeCommandKind.RefreshAssetDatabase;
            using var observation = refresh ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, queuedCommand.RequestCancellation);
            var recovery = await refreshAssetDatabaseRecoveryCoordinator.ExecuteAsync(
                path, requestId, command,
                UnityToolTimeouts.RefreshAssetDatabaseActivation, UnityToolTimeouts.StatusCommand, timeout,
                UnityToolTimeouts.ReconnectPollInterval, observation?.Token ?? ct,
                refresh ? queuedCommand.ReportCompilationErrors : null, queuedCommand.Timing
            );
            session.MarkReachable(recovery.Reachable);
            bridgeClient.TryGetLiveHandshake(path, out var current);
            return WasNotStarted(recovery.Result) ? null : ListCompileErrors(recovery.Result, current?.EditorLogPath);
        }

        // an exit can only be told apart from a reload if the process was visible while the Editor was connected.
        bridgeClient.TryGetLiveHandshake(path, out var live);
        var monitoredProcessId = live?.EditorProcessId;
        var editor = environmentInspector.TryReadProcessRuntime(monitoredProcessId);
        command.AttachOnly = false;
        var execution = await SendAsync(resumeOnly: false);
        if (execution.FailureKind == BridgeRuntimeFailureKind.SessionChanged)
            return null;
        if (execution is { Handshake: null, CommandSent: false } && environmentInspector.ReadReloadDuration(path) != null)
            return null; // the reload began after the project was prepared
        editor ??= environmentInspector.TryReadProcessRuntime(monitoredProcessId);
        var originalProcessId = monitoredProcessId;
        var acknowledged = WasAcknowledged(execution);
        // the other commands have the same effect if they run twice
        var runsOnce = BridgeCommandKinds.IsTest(kind) || kind == BridgeCommandKind.ProjectSettings && command.Args is not ["get", ..];

        // a lost response must not authorize discarding newer edits or mutating a different recording.
        var canReplay = kind switch
        {
            BridgeCommandKind.DiscardScenes => false,
            BridgeCommandKind.Record => command.Args is ["action=status" or "action=poll"],
            _ => true,
        };
        if (canReplay && ShouldReplayRequest(execution))
        {
            // a domain reload drops the connection, not the request. a test run can reload many times,
            // and slowly, so keep reattaching to the original ID while the same Editor process lives.
            while (true)
            {
                // commands other than snippets reattach by repeating the original command and ID
                command.AttachOnly = acknowledged && runsOnce;
                var replay = await SendAsync(resumeOnly: kind == BridgeCommandKind.ExecuteCode, originalProcessId);
                acknowledged |= replay.CommandSent && WasAcknowledged(replay);
                execution = replay.FailureKind == BridgeRuntimeFailureKind.ProcessExited ? replay : SelectReplayResult(execution, replay);
                if (editor is null || !ShouldReplayRequest(execution) || !IsReconnecting(replay) || EditorExited())
                    break;
                await Task.Delay(UnityToolTimeouts.ReconnectPollInterval, ct);
            }
        }
        if (execution.FailureKind == BridgeRuntimeFailureKind.ProcessExited || ShouldReplayRequest(execution) && EditorExited())
        {
            var diagnostic = $"Unity Editor process {originalProcessId} exited while `{command.CommandType}` was running.";
            if (EditorLogProgress.ReadRecentCrash(execution.Handshake!.EditorLogPath) is { } crash)
                diagnostic += $"\n{crash}";
            execution = BridgeClientResult.Failure(execution.Handshake, BridgeRuntimeFailureKind.ProcessExited, diagnostic, execution.CommandSent);
            session.MarkReachable(false);
        }

        var result = ListCompileErrors(
            execution.Result ?? ToToolExecutionResult(path, command.CommandType, execution, timeout, environmentInspector),
            execution.Handshake?.EditorLogPath);
        if (kind == BridgeCommandKind.RunTestsPlayer)
            await ShutdownTestPlayersAsync(path, result);
        // edits made since the request must not be discarded by a repeated one
        return kind != BridgeCommandKind.DiscardScenes
               && (WasNotStarted(result) || !acknowledged && result.Diagnostic == BridgeContract.UnknownRequestDiagnostic)
            ? null
            : result;

        static bool WasNotStarted(ToolExecutionResult result) =>
            result.Diagnostic?.StartsWith(BridgeContract.NotStartedDiagnostic, StringComparison.Ordinal) == true;

        static bool WasAcknowledged(BridgeClientResult result) =>
            result.FailureKind is not (BridgeRuntimeFailureKind.SendFailed or BridgeRuntimeFailureKind.StartAckDisconnected)
            && result.Result?.Diagnostic != BridgeContract.UnknownRequestDiagnostic;

        // Unity remembers only that the last compilation failed. its log still lists the errors.
        ToolExecutionResult ListCompileErrors(ToolExecutionResult result, string? logPath)
        {
            if (result is { Outcome: ToolOutcome.CompileError, Diagnostic: { } diagnostic }
                && diagnostic.EndsWith(BridgeContract.CompileErrorEnding, StringComparison.Ordinal)
                && environmentInspector.ReadLatestCompilationDiagnostics(logPath).ErrorText is { Length: > 0 } errors)
                result.Diagnostic = BridgeCommandKinds.IsTest(kind)
                    ? $"Tests blocked: {new StringReader(errors).ReadLine()}"
                    : $"{diagnostic.TrimEnd('.')}:\n{errors}";
            return result;
        }

        bool EditorExited() => editor is { } original && environmentInspector.TryReadProcessRuntime(original.ProcessId) != original;

        async Task<BridgeClientResult> SendAsync(bool resumeOnly, int? expectedProcessId = null)
        {
            var response = await bridgeClient.ExecuteCommandAsync(
                path, requestId, command, timeout, monitoredProcessId, ct,
                BridgeCommandKinds.SupportsCancellation(kind) || kind == BridgeCommandKind.Record
                    ? queuedCommand.RequestCancellation : default,
                waitForCompletion: clientWaits != null && BridgeCommandKinds.IsTest(kind),
                admitted: queuedCommand.Started, resumeOnly: resumeOnly, expectedSessionId: expectedSessionId,
                expectedProcessId: expectedProcessId,
                timing: queuedCommand.Timing
            );
            if (response.Handshake is { } handshake)
            {
                monitoredProcessId = handshake.EditorProcessId > 0 ? handshake.EditorProcessId : monitoredProcessId;
                await projectRegistry.UpdateFromHandshakeAsync(handshake, ct);
            }
            if (response.Handshake is null || response.FailureKind == BridgeRuntimeFailureKind.ProcessExited)
                session.MarkReachable(false);
            return response;
        }
    }

    internal static ToolExecutionResult ToToolExecutionResult(
        string projectPath,
        string commandType,
        BridgeClientResult execution,
        TimeSpan timeout
    )
    {
        if (execution.Result is { } result)
            return result;

        if (execution.FailureKind is null)
            return ToolExecutionResult.NotConnected(projectPath);

        var diagnostic = string.IsNullOrWhiteSpace(execution.FailureDiagnostic)
            ? $"Unity did not complete `{commandType}`."
            : execution.FailureDiagnostic;

        return execution.FailureKind is BridgeRuntimeFailureKind.SendTimedOut
            or BridgeRuntimeFailureKind.StartAckTimedOut
            or BridgeRuntimeFailureKind.ResultTimedOut
            ? ToolExecutionResult.Timeout(timeout, diagnostic)
            : ToolExecutionResult.NotConnected(projectPath, diagnostic);
    }

    internal static ToolExecutionResult ToToolExecutionResult(
        string projectPath,
        string commandType,
        BridgeClientResult execution,
        TimeSpan timeout,
        UnityProjectEnvironmentInspector environmentInspector,
        UnityProjectEnvironmentSnapshot? snapshot = null
    )
    {
        var fallback = ToToolExecutionResult(projectPath, commandType, execution, timeout);
        if (execution.Result is null
            && environmentInspector.TryReadIdleCloseDiagnostic(projectPath) is { } idleDiagnostic)
            return ToolExecutionResult.NotConnected(projectPath, idleDiagnostic);

        if (execution.Result is not null || execution.Handshake is not null || execution.FailureKind is null)
            return fallback;

        var diagnostic = UnityProjectOfflinePreflight.ResolveBlockedDiagnostic(
            environmentInspector,
            projectPath,
            execution,
            snapshot
        );

        if (string.IsNullOrWhiteSpace(diagnostic))
            return fallback;

        diagnostic = FormatBlockedDiagnosticForCommand(commandType, diagnostic);
        if (diagnostic == fallback.Diagnostic)
            return fallback;

        return fallback.Outcome == ToolOutcome.Timeout
            ? ToolExecutionResult.Timeout(timeout, diagnostic)
            : ToolExecutionResult.NotConnected(projectPath, diagnostic);
    }

    internal static string FormatBlockedDiagnosticForCommand(string commandType, string diagnostic) =>
        commandType == BridgeCommandTypes.RefreshAssetDatabase
        && diagnostic == UnityProjectEnvironmentProbe.SafeModeDiagnostic
            ? UnityProjectEnvironmentProbe.RefreshAssetDatabaseSafeModeDiagnostic
            : diagnostic;

    internal static bool ShouldReplayRequest(BridgeClientResult execution) =>
        execution.Handshake is not null
        && execution.FailureKind is BridgeRuntimeFailureKind.SendFailed
            or BridgeRuntimeFailureKind.SendTimedOut
            or BridgeRuntimeFailureKind.StartAckDisconnected
            or BridgeRuntimeFailureKind.StartAckTimedOut
            or BridgeRuntimeFailureKind.ResultDisconnected
            or BridgeRuntimeFailureKind.ResultTimedOut;

    // a reloading Editor refuses connections or drops the handshake until its new domain listens.
    internal static bool IsReconnecting(BridgeClientResult replay) =>
        ShouldReplayRequest(replay)
        || replay is { Handshake: null, FailureKind: BridgeRuntimeFailureKind.ConnectTimedOut
            or BridgeRuntimeFailureKind.HandshakeDisconnected or BridgeRuntimeFailureKind.InvalidHandshake };

    // a replay that never reached Unity says nothing about the command already in flight.
    internal static BridgeClientResult SelectReplayResult(
        BridgeClientResult execution,
        BridgeClientResult retriedExecution
    ) => retriedExecution is { Handshake: null, FailureKind: BridgeRuntimeFailureKind.ConnectTimedOut }
         || execution.CommandSent && !retriedExecution.CommandSent
        ? execution
        : retriedExecution;
}
