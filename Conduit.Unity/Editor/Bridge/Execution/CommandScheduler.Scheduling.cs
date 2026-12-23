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
                    RejectUnknownRequest();
                return;
            }

            if (message.command == null)
                return;

            var commandType = message.command.command_type;
            var incomingCommandKind = BridgeCommandKinds.Parse(commandType);
            if (incomingCommandKind is BridgeCommandKind.Status or BridgeCommandKind.Restart
                or BridgeCommandKind.CompilationReferences or BridgeCommandKind.AssemblyBlob)
            {
                // a status probe, a confirmed restart and compiler metadata cannot wait behind a suspended command
                _ = AcknowledgeAndExecuteImmediateAsync(clientId, requestId, message);
                return;
            }

            ClearStaleRestoredOperation();

            if (TryReattach(clientId, requestId, commandType))
                return;
            if (message.command.attach_only)
            {
                RejectUnknownRequest();
                return;
            }

            if (!BridgeCommandKinds.CanRunAlongsideSnippets(incomingCommandKind))
                pendingResults.ReleaseExclusive();
            var pendingOperation = CreateOperation(clientId, message, incomingCommandKind);
            _ = AcknowledgeQueuedCommandAsync(pendingOperation);
            UpdateSnapshot();

            void RejectUnknownRequest()
                => _ = sendResult(clientId, requestId, BridgeCommandResult.Error(BridgeContract.UnknownRequestDiagnostic), null);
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

                if (!testRunMonitor.Cancel())
                    ConduitDiagnostics.Warn($"Could not cancel Unity request '{requestId}'.");

                return;
            }

            if (operation.SnippetLogs != null)
                return;

            var result = operation.Kind switch
            {
                BridgeCommandKind.ExecuteCode or BridgeCommandKind.DiscardScenes => BridgeCommandResult.RequestCancelled(),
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
                        "This discard still belongs to its original connection. Check `status` before you try again."), commandType);
                else
                    _ = SendResultAsync(clientId, WithdrawQueuedDiscard(operation));
                return true;
            }
            operation.ClientID = clientId;
            operation.DetachedAt = 0;
            _ = AcknowledgeQueuedCommandAsync(operation);
            UpdateSnapshot();
            return true;

            bool Matches(string stored) => commandType == null
                ? stored is BridgeCommandTypes.ExecuteCode or BridgeCommandTypes.RefreshAssetDatabase or BridgeCommandTypes.ReimportAssets
                : stored == commandType;

            void RejectConflictingCommand() => _ = sendResult(clientId, requestId, BridgeCommandResult.Error(
                commandType == null
                    ? "This call cannot be continued. It was not run again."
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
                IncludeBackgroundLogs = command.include_background_logs,
                RebuildCache = command.rebuild_cache,
                ToolUsageStartedUtcTicks = usageStartedUtcTicks,
                Args = command.args ?? Array.Empty<string>(),
                Artifacts = command.artifacts ?? Array.Empty<BridgeArtifact>(),
            };
            schedule.Enqueue(operation);
            return operation;
        }

        async Task AcknowledgeAndExecuteImmediateAsync(int clientId, string requestId, BridgeMessage message)
        {
            var command = message.command!;
            var started = command.track_usage ? ConduitToolUsage.BeginCall(command.command_type) : 0L;
            if (!await sendStarted(clientId, requestId, command.command_type).ConfigureAwait(false))
                return;

            EnqueueMainThreadAction(() =>
            {
                // another command can block this thread before it gets here
                if (message.TryAnswer())
                    _ = ExecuteImmediateAsync(clientId, requestId, command, started);
            });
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
