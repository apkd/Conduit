namespace Conduit;

public sealed partial class UnityBridgeClient
{
    static readonly TimeSpan processExitConfirmationWindow = TimeSpan.FromMilliseconds(250);

    internal async Task<BridgeClientResult> ExecuteIdempotentCommandAsync(
        string projectPath,
        string requestId,
        BridgeCommand command,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var result = await ExecuteCommandAsync(
            projectPath,
            requestId,
            command,
            timeout,
            processIdHint: null,
            ct
        );
        if (result.Handshake is null
            || result.FailureKind is not (BridgeRuntimeFailureKind.SendFailed
                or BridgeRuntimeFailureKind.SendTimedOut
                or BridgeRuntimeFailureKind.StartAckDisconnected
                or BridgeRuntimeFailureKind.StartAckTimedOut
                or BridgeRuntimeFailureKind.ResultDisconnected
                or BridgeRuntimeFailureKind.ResultTimedOut))
            return result;

        return await ExecuteCommandAsync(
            projectPath,
            requestId,
            command,
            timeout,
            processIdHint: null,
            ct
        );
    }

    static async Task<BridgeClientResult> WaitForCommandResultAsync(
        BridgeClientConnection connection,
        BridgeProjectHandshake handshake,
        string requestId,
        string commandType,
        TimeSpan timeout,
        BridgeCommand command,
        CancellationToken commandCancellation,
        CancellationToken ct,
        bool waitForCompletion,
        TaskCompletionSource? admitted,
        bool resumeOnly,
        Action<string>? onCompilationErrors,
        OperationTiming? timing
    )
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        // A caller can stop waiting, but an admitted run owns its barrier until the peer settles it.
        using var lifetime = admitted is not null || waitForCompletion
            ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        var discard = commandType == BridgeCommandTypes.DiscardScenes;
        var record = commandType == BridgeCommandTypes.RecordSession;
        using var cancellationMonitorCts = !record && (commandCancellation.CanBeCanceled || discard)
            ? CancellationTokenSource.CreateLinkedTokenSource(commandCancellation)
            : null;
        var resultToken = lifetime?.Token ?? timeoutCts.Token;
        var commandSent = false;
        var cancellationTask = Task.CompletedTask;
        Task<BridgeClientResult?>? processExitTask = null;
        var pending = connection.RegisterRequest(requestId, commandType, onCompilationErrors);

        try
        {
            var dispatch = timing?.Measure("dispatch");
            if (await connection.SendCommandAsync(requestId, command, timeoutCts.Token, resumeOnly,
                    cancelBeforeSend: !resumeOnly && (admitted is not null || discard || record) ? commandCancellation : default) is { } notSent)
                return notSent;

            dispatch?.Dispose();
            var acknowledgement = timing?.Measure("acknowledgement");
            commandSent = true;
            pending.MarkSent();
            // A recording outlives each observation. Detach after sending the complete frame, without cancelling Unity work.
            using var observation = record ? commandCancellation.Register(pending.StopWaiting) : default;
            if (cancellationMonitorCts is not null)
                cancellationTask = SendCancellationWhenRequestedAsync(connection, requestId, commandType,
                    commandCancellation, discard ? timeoutCts.Token : default, cancellationMonitorCts.Token);
            processExitTask = CreateProcessExitTask(
                handshake,
                commandType,
                commandSent,
                resultToken
            );

            var startWaitTask = connection.WaitForCommandStartedAsync(pending, admitted is null ? timeoutCts.Token : resultToken, ct);
            if (processExitTask is not null)
            {
                var completedStartTask = await Task.WhenAny(startWaitTask, processExitTask);
                if (ReferenceEquals(completedStartTask, processExitTask) && await processExitTask is { } processFailure)
                    return processFailure;
            }

            var startOutcome = await startWaitTask;
            acknowledgement?.Dispose();
            if (startOutcome.Failure is { } startFailure)
                return await PreferProcessExitAsync(startFailure, processExitTask);

            // "unknown request" is an answer, but no acknowledgement
            if (startOutcome.FinalResult?.Result?.Diagnostic != BridgeContract.UnknownRequestDiagnostic)
                admitted?.TrySetResult();
            if (startOutcome.FinalResult is { } earlyResult)
                return earlyResult;

            using var response = timing?.Measure("response");
            var waitForResultTask = connection.WaitForResultAsync(pending, timeout, resultToken, ct);
            if (processExitTask is not null)
            {
                var completedTask = await Task.WhenAny((Task)waitForResultTask, processExitTask);
                if (ReferenceEquals(completedTask, processExitTask) && await processExitTask is { } processFailure)
                    return processFailure;
            }

            return await PreferProcessExitAsync(await waitForResultTask, processExitTask);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return commandSent
                ? BridgeClientResult.Failure(
                    handshake,
                    BridgeRuntimeFailureKind.ResultTimedOut,
                    $"Unity did not finish `{commandType}` within {ConduitText.FormatDuration(timeout)}.",
                    commandSent
                )
                : BridgeClientResult.Failure(
                    handshake,
                    BridgeRuntimeFailureKind.SendTimedOut,
                    $"Could not send `{commandType}` to Unity in time.",
                    commandSent
                );
        }
        finally
        {
            connection.RemoveRequest(requestId, pending);
            cancellationMonitorCts?.Cancel();
            await cancellationTask;
            timeoutCts.Cancel();
            lifetime?.Cancel();

            if (processExitTask is not null)
                await processExitTask;
        }

        static async Task SendCancellationWhenRequestedAsync(BridgeClientConnection connection, string requestId,
            string commandType, CancellationToken caller, CancellationToken discardDeadline, CancellationToken wake)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, wake);
            }
            catch (OperationCanceledException) { }

            // either deadline can expire first; a discard can be withdrawn while it is queued.
            if (!caller.IsCancellationRequested && !discardDeadline.IsCancellationRequested)
                return;

            using var sendCts = new CancellationTokenSource(commandCancellationSendTimeout);
            await connection.SendCancelCommandAsync(requestId, commandType, sendCts.Token);
        }
    }

    internal static async Task<BridgeClientResult> PreferProcessExitAsync(
        BridgeClientResult execution,
        Task<BridgeClientResult?>? processExitTask,
        TimeProvider? timeProvider = null
    )
    {
        if (processExitTask is null
            || execution.FailureKind is not (BridgeRuntimeFailureKind.StartAckDisconnected
                or BridgeRuntimeFailureKind.ResultDisconnected))
            return execution;

        // pipe EOF can precede the OS process-exit signal; briefly let the stronger diagnosis win.
        try
        {
            return await processExitTask.WaitAsync(
                processExitConfirmationWindow,
                timeProvider ?? TimeProvider.System
            ) ?? execution;
        }
        catch (TimeoutException)
        {
            return execution;
        }
    }
}
