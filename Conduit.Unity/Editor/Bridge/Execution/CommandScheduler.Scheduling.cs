#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit
{
    sealed partial class CommandScheduler
    {
        void ProcessEvent(SchedulerEvent schedulerEvent)
        {
            switch (schedulerEvent.Kind)
            {
                case SchedulerEventKind.Connected:
                    RestoreSession();
                    break;
                case SchedulerEventKind.Command:
                    if (schedulerEvent.Message != null)
                        HandleCommand(schedulerEvent.ClientId, schedulerEvent.Message);

                    break;
                case SchedulerEventKind.Disconnected:
                    HandleClientDisconnected(schedulerEvent.ClientId);
                    break;
            }
        }

        void RestoreSession(PendingOperationState? savedOperation = null)
        {
            if (schedule.ActiveCommandType != null)
                return;

            if ((savedOperation ?? OperationPersistence.RestoreActiveOperation()) is not { } restoredOperation)
            {
                OperationPersistence.ClearPendingTestCompletion();
                UpdateSnapshot();
                return;
            }

            if (restoredOperation.Timings is { } timings)
            {
                timings.Record(BridgePhase.Reload, timings.reload);
                timings.started = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            schedule.RestoreExclusive(restoredOperation);
            UpdateSnapshot();
            ResumeRestoredOperation();
        }

        void HandleCommand(int clientId, BridgeMessage message)
        {
            if (message.request_id is not { Length: > 0 } requestId)
                return;

            if (message.message_type == BridgeMessageTypes.CancelCommand)
            {
                HandleCommandCancellation(clientId, requestId);
                return;
            }

            if (message.message_type == BridgeMessageTypes.ResumeCommand)
            {
                if (!TryReattach(clientId, requestId))
                    _ = sendResult(
                        clientId, requestId,
                        BridgeCommandResult.Error("The original request is no longer available to resume. Its effects may already have occurred; the command was not re-executed."),
                        null
                    );
                return;
            }

            if (message.command == null)
                return;

            var commandType = message.command.command_type;
            var incomingCommandKind = BridgeCommandKinds.Parse(commandType);
            if (incomingCommandKind == BridgeCommandKind.Status)
            {
                // status should answer immediately even when a long-running editor operation is active
                _ = AcknowledgeAndExecuteStatusAsync(
                    clientId,
                    message.request_id,
                    message.command.track_usage
                        ? ConduitToolUsage.BeginCall(BridgeCommandTypes.Status)
                        : 0L,
                    message.command.include_background_logs
                );
                return;
            }

            ClearStaleRestoredOperation();

            if (TryReattach(clientId, requestId, commandType))
                return;

            if (!BridgeCommandKinds.CanRunAlongsideSnippets(incomingCommandKind))
                pendingResults.ReleaseExclusive();
            var pendingOperation = CreateOperation(clientId, message, incomingCommandKind);
            _ = AcknowledgeQueuedCommandAsync(pendingOperation);
            UpdateSnapshot();
        }

        void HandleCommandCancellation(int clientId, string requestId)
        {
            var operation = schedule.Find(requestId);
            if (operation == null || operation.ClientID != clientId || !BridgeCommandKinds.SupportsCancellation(operation.Kind))
                return;

            if (operation == activeOperation)
            {
                if (operation.Kind == BridgeCommandKind.DiscardScenes)
                    return; // a scene reload can only be withdrawn before it starts

                var cancelled = operation.Kind == BridgeCommandKind.Record
                    ? RecordTool.CancelWait()
                    : testRunMonitor.Cancel();
                if (!cancelled)
                    ConduitDiagnostics.Warn($"Could not cancel Unity request '{requestId}'.");

                return;
            }

            if (operation.SnippetLogs != null)
                return;

            var result = operation.Kind switch
            {
                BridgeCommandKind.ExecuteCode or BridgeCommandKind.DiscardScenes => BridgeCommandResult.RequestCancelled(),
                BridgeCommandKind.Record => new BridgeCommandResult
                    {
                        outcome = ToolOutcome.Cancelled,
                        diagnostic = "The recording wait was cancelled; any active recording continues in the background.",
                    },
                _ => RunTestsTool.CreateRequestCancelledResult(),
            };
            FinishOperation(operation, result);
            _ = PublishResultAsync(operation, result);
        }

        void ClearStaleRestoredOperation()
        {
            if (activeOperation is not { IsRestored: true } restored ||
                !OperationPersistence.IsStaleRestoredOperation(
                    restored, restored.Kind,
                    testRunMonitor.IsAnyTestRunActive()
                ))
                return;

            schedule.Remove(restored);
            StopOperationHooks();
            OperationPersistence.ClearActiveOperation();
            UpdateSnapshot();
        }

        bool TryReattach(int clientId, string requestId, string? commandType = null)
        {
            if (pendingResults.Find(requestId) is { } result)
            {
                ReleaseSnippetCancellation(requestId);
                if (Matches(result.CommandType))
                    _ = SendResultAsync(clientId, result);
                else
                    RejectConflictingCommand();
                return true;
            }

            if (schedule.Find(requestId) is not { } operation)
                return false;
            if (!Matches(operation.CommandType))
            {
                if (operation.Cancellation == null)
                    ReleaseSnippetCancellation(requestId);
                RejectConflictingCommand();
                return true;
            }

            if (operation.Cancellation != null && !operation.Cancellation.IsOwnedBy(clientId))
                return true; // An already accepted reconnect superseded this inbound frame.
            if (operation.Kind == BridgeCommandKind.DiscardScenes && operation != activeOperation
                && operation.ClientID != clientId)
            {
                // a retry may read the outcome, but only the original connection can authorize a pending discard.
                if (isClientConnected(operation.ClientID))
                    _ = sendResult(clientId, requestId, BridgeCommandResult.Error(
                        "This discard is pending on its original connection. Check 'status' before retrying."), commandType);
                else
                    _ = SendResultAsync(clientId, WithdrawQueuedDiscard(operation));
                return true;
            }
            operation.ClientID = clientId;
            _ = AcknowledgeQueuedCommandAsync(operation);
            UpdateSnapshot();
            return true;

            bool Matches(string stored) => commandType == null
                ? stored is BridgeCommandTypes.ExecuteCode or BridgeCommandTypes.RefreshAssetDatabase or BridgeCommandTypes.ReimportAssets
                : stored == commandType;

            void RejectConflictingCommand() => _ = sendResult(clientId, requestId, BridgeCommandResult.Error(
                commandType == null
                    ? "This command cannot be resumed. It was not re-executed."
                    : "Request ID is already assigned to a different tool."), commandType);
        }

        PendingOperationState CreateOperation(int clientId, BridgeMessage message, BridgeCommandKind commandKind)
        {
            var command = message.command!;
            command.Timings?.Split(BridgePhase.Pickup);
            // queueing is Unity-side latency, so timing starts when the editor accepts the request.
            long usageStartedUtcTicks = command.track_usage
                ? ConduitToolUsage.BeginCall(command.command_type)
                : 0L;
            var operation = new PendingOperationState
            {
                RequestID = message.request_id!,
                Timings = command.Timings,
                CommandType = command.command_type,
                Kind = commandKind,
                Cancellation = commandKind == BridgeCommandKind.ExecuteCode
                    ? snippetCancellations.GetOrAdd(message.request_id!, _ => new(clientId))
                    : null,
                ClientID = clientId,
                Target = command.target,
                Snippet = command.snippet,
                DisplayName = command.display_name,
                TestFilter = command.test_filter,
                IncludeTestNames = command.include_test_names,
                IsAsync = command.@async,
                IncludeBackgroundLogs = command.include_background_logs,
                RebuildCache = command.rebuild_cache,
                ToolUsageStartedUtcTicks = usageStartedUtcTicks,
                Args = command.args ?? Array.Empty<string>(),
                Artifacts = command.artifacts ?? Array.Empty<BridgeArtifact>(),
            };
            schedule.Enqueue(operation);
            return operation;
        }

        async Task AcknowledgeAndExecuteStatusAsync(
            int clientId,
            string requestId,
            long usageStartedUtcTicks,
            bool includeBackgroundLogs
        )
        {
            if (!await sendStarted(clientId, requestId, BridgeCommandTypes.Status).ConfigureAwait(false))
                return;

            EnqueueMainThreadAction(
                () => _ = ExecuteStatusAsync(clientId, requestId, usageStartedUtcTicks, includeBackgroundLogs)
            );
        }

        async Task AcknowledgeQueuedCommandAsync(PendingOperationState operation)
        {
            if (operation.IsAcknowledged)
            {
                if (operation.ClientID > 0)
                    await sendStarted(operation.ClientID, operation.RequestID, operation.CommandType).ConfigureAwait(false);

                return;
            }

            if (operation.ClientID <= 0)
                return;

            var clientId = operation.ClientID;
            var acknowledged = await sendStarted(
                clientId,
                operation.RequestID,
                operation.CommandType
            ).ConfigureAwait(false);
            EnqueueMainThreadAction(
                () => CompleteAcknowledgement(operation, clientId, acknowledged)
            );
        }

        void EnqueueMainThreadAction(Action action)
        {
            pendingMainThreadActions.Enqueue(action);
            Volatile.Write(ref pumpRequested, 1);
            EditorWake.Signal();
        }

        void CompleteAcknowledgement(PendingOperationState operation, int clientId, bool acknowledged)
        {
            if (schedule.Find(operation.RequestID) != operation || operation.IsAcknowledged)
                return;

            if (acknowledged)
                operation.IsAcknowledged = true;
            else if (operation.ClientID == clientId || operation.ClientID == 0)
            {
                if (operation.Kind == BridgeCommandKind.DiscardScenes)
                    WithdrawQueuedDiscard(operation);
                else
                    FinishOperation(operation, BridgeCommandResult.Error("Command was not acknowledged."));
            }
        }

        void PumpQueuedCommands()
        {
            while (schedule.StartNext() is { } operation)
            {
                operation.Timings?.BeginExecution();
                UpdateSnapshot();
                if (BridgeCommandKinds.CanRunAlongsideSnippets(operation.Kind))
                    _ = ExecuteSharedAsync(operation);
                else
                {
                    // Persist before side effects that can reload the domain.
                    OperationPersistence.SaveActiveOperation(operation, operation.Kind);
                    _ = ExecuteAcceptedCommandAsync(operation, operation.Kind);
                }
            }
        }

    }
}
