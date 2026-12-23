using Microsoft.Extensions.Logging;
using ZLogger;

namespace Conduit;

sealed class RefreshAssetDatabaseRecoveryCoordinator(
    UnityBridgeClient bridgeClient,
    UnityProjectRegistry projectRegistry,
    UnityProjectEnvironmentInspector environmentInspector,
    UnitySceneReloadPromptRecovery sceneReloadPromptRecovery,
    ILogger<RefreshAssetDatabaseRecoveryCoordinator> logger)
{
    internal async Task<RefreshAssetDatabaseRecoveryResult> ExecuteAsync(
        string projectPath,
        string requestId,
        BridgeCommand command,
        TimeSpan activationTimeout,
        TimeSpan statusTimeout,
        TimeSpan progressWindow,
        TimeSpan reconnectDelay,
        CancellationToken ct,
        Action<string>? onCompilationErrors = null,
        OperationTiming? timing = null
    )
    {
        var snapshot = environmentInspector.Inspect(projectPath);
        bridgeClient.TryGetLiveHandshake(projectPath, out var initialHandshake);
        var processId = EditorPid(initialHandshake);
        var editor = environmentInspector.TryReadProcessRuntime(processId);
        var logPath = snapshot.MatchedProcess == null && initialHandshake?.EditorLogPath is { Length: > 0 } knownLog
            ? knownLog : environmentInspector.ResolveEditorLogPath(snapshot);
        var initialLog = environmentInspector.GetEditorLogSnapshot(logPath);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = observation.Token;
        var receipt = ReceiveImportResultAsync();
        try
        {
            if (!await FinishedWithinAsync(activationTimeout))
            {
                // a native reload prompt can block the main thread while the original request is still on the pipe.
                bridgeClient.TryGetLiveHandshake(projectPath, out var pendingHandshake);
                await sceneReloadPromptRecovery.TryDismissAsync(projectPath, EditorPid(pendingHandshake), ct);
                var previousLog = initialLog;
                string? previousBusyState = null;
                while (!await FinishedWithinAsync(progressWindow))
                {
                    if (Exited(editor))
                        return ProcessExited();

                    var latest = environmentInspector.GetEditorLogSnapshot(logPath);
                    if (latest.HasActivitySince(previousLog))
                    {
                        previousLog = latest;
                        continue;
                    }

                    var status = await bridgeClient.ExecuteCommandAsync(projectPath, BridgeIdentifiers.CreateRequestId(),
                        new() { CommandType = BridgeCommandTypes.Status }, statusTimeout, processId, ct);
                    if (receipt.IsCompleted)
                        break;
                    if (status.FailureKind == BridgeRuntimeFailureKind.ProcessExited || Exited(editor))
                        return ProcessExited();

                    var ping = status.Result is { Outcome: ToolOutcome.Success, ReturnValue: { Length: > 0 } payload }
                        && UnityPingSnapshotParser.TryParse(payload, out var parsed) ? parsed : null;
                    var state = ping == null ? null : DescribeRefreshRecoveryState(ping);
                    var afterStatus = environmentInspector.GetEditorLogSnapshot(logPath);
                    if (afterStatus.HasActivitySince(latest) || ping != null && IsRefreshStillBusy(ping) && previousBusyState != state)
                    {
                        previousLog = afterStatus;
                        previousBusyState = state;
                        continue;
                    }

                    var diagnostic = BuildTimeoutDiagnostic(command.CommandType, progressWindow, acknowledged.Task.IsCompleted,
                        state, status.FailureDiagnostic ?? status.Result?.Diagnostic);
                    return new(ToolExecutionResult.Timeout(progressWindow, diagnostic), status.Handshake != null);
                }
            }

            var execution = await receipt;
            if (execution.FailureKind == BridgeRuntimeFailureKind.ProcessExited)
                return ProcessExited(execution.FailureDiagnostic);
            if (execution.Handshake is { } handshake)
                await projectRegistry.UpdateFromHandshakeAsync(handshake, ct);
            var result = UnityProjectOperations.ToToolExecutionResult(
                projectPath, command.CommandType, execution, activationTimeout, environmentInspector, snapshot);
            return new(result, execution.Handshake != null);
        }
        finally
        {
            if (!receipt.IsCompleted)
                await observation.CancelAsync();
            await ((Task)receipt).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task<BridgeClientResult> ReceiveImportResultAsync()
        {
            // retain the subscription through both ACK and result; synchronous imports can delay either.
            var originalEditor = editor;
            for (bool resume = false; ; resume = true)
            {
                var execution = await bridgeClient.ExecuteCommandAsync(projectPath, requestId, command, activationTimeout,
                    processId, token, admitted: acknowledged, resumeOnly: resume, onCompilationErrors: onCompilationErrors,
                    timing: timing);
                if (execution.Result != null)
                {
                    // Unity starts nothing before it acknowledges it, so a request that it never saw had no effect.
                    if (resume && !acknowledged.Task.IsCompleted && execution.Result.Diagnostic == BridgeContract.UnknownRequestDiagnostic)
                        execution.Result.Diagnostic = BridgeContract.NotStartedDiagnostic;
                    if (resume && execution.Result.Outcome == ToolOutcome.Exception)
                        execution.Result.Diagnostic = $"{execution.Result.Diagnostic}\n'{command.CommandType}' was not repeated after reconnecting.".TrimStart();
                    return execution;
                }
                if (!resume && originalEditor == null)
                    originalEditor = environmentInspector.TryReadProcessRuntime(EditorPid(execution.Handshake));
                if (Exited(originalEditor))
                    return BridgeClientResult.Failure(execution.Handshake, BridgeRuntimeFailureKind.ProcessExited,
                        $"Unity editor process {originalEditor?.ProcessId} exited during '{command.CommandType}'.", execution.CommandSent);
                if (!(resume ? UnityProjectOperations.IsReconnecting(execution) : UnityProjectOperations.ShouldReplayRequest(execution)))
                    return execution;

                // a lost ACK or result can follow a completed import. only its ID is safe to send again.
                if (!resume)
                    logger.ZLogInformation($"Reconnecting to '{command.CommandType}' request {requestId} for {projectPath} after {execution.FailureKind}.");
                else
                    await Task.Delay(reconnectDelay, token);
            }
        }

        async Task<bool> FinishedWithinAsync(TimeSpan interval)
        {
            try { await receipt.WaitAsync(interval, ct); }
            catch (TimeoutException) { return receipt.IsCompleted; }
            return true;
        }

        int? EditorPid(BridgeProjectHandshake? hello) => snapshot.MatchedProcess?.ProcessId
            ?? (hello is { CanMonitorProcess: true, EffectiveProcessId: > 0 } ? hello.EffectiveProcessId : null);

        bool Exited(UnityEditorProcessRuntimeInfo? runtime) => runtime is { } initial
            && environmentInspector.TryReadProcessRuntime(initial.ProcessId) != initial;

        RefreshAssetDatabaseRecoveryResult ProcessExited(string? diagnostic = null)
        {
            diagnostic ??= $"Unity exited during '{command.CommandType}'.";
            var errors = environmentInspector.ReadCompilationDiagnosticsSince(logPath, initialLog.Length).ErrorText;
            if (!string.IsNullOrWhiteSpace(errors))
                diagnostic += $"\n\nLatest editor log compilation errors observed after refresh started:\n{errors}";
            return new(ToolExecutionResult.NotConnected(projectPath, diagnostic), false);
        }
    }

    internal static bool IsRefreshStillBusy(UnityPingSnapshot pingSnapshot) =>
        pingSnapshot.IsCompiling || pingSnapshot.IsUpdating
        || BridgeCommandKinds.IsAssetImport(BridgeCommandKinds.Parse(pingSnapshot.ActiveCommandType));

    static string DescribeRefreshRecoveryState(UnityPingSnapshot pingSnapshot) =>
        $"is_compiling={(pingSnapshot.IsCompiling ? "true" : "false")}, "
        + $"is_updating={(pingSnapshot.IsUpdating ? "true" : "false")}, "
        + $"active_command_type='{pingSnapshot.ActiveCommandType ?? "<none>"}'";

    internal static string BuildTimeoutDiagnostic(string commandType, TimeSpan window, bool acknowledged,
        string? lastObservedState, string? lastStatusIssue)
    {
        var status = lastObservedState != null ? $" Last observed status: {lastObservedState}."
            : lastStatusIssue != null ? $" Last status issue: {lastStatusIssue}" : string.Empty;
        return $"Unity did not confirm {(acknowledged ? "completion" : "receipt")} of '{commandType}' within {window}. The import was not repeated.{status}";
    }
}
