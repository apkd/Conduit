#nullable enable

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit
{
    sealed partial class CommandScheduler
    {
        // connection callbacks may arrive outside editor update; mutable scheduler state stays pump-owned
        readonly ConcurrentQueue<SchedulerEvent> pendingEvents = new();
        readonly ConcurrentQueue<Action> pendingMainThreadActions = new();
        readonly EditorCommandSchedule schedule = new();
        readonly ConcurrentDictionary<string, SnippetCancellation> snippetCancellations = new();
        readonly Func<int, string, string?, Task<bool>> sendStarted;
        readonly Func<int, string, BridgeCommandResult, string?, Task<bool>> sendResult;
        readonly Func<PendingOperationState, CancellationToken, Task<BridgeCommandResult>> executeSnippet;
        readonly Func<int, bool> isClientConnected;
        readonly ToolLogCapture logCapture = new();
        readonly EditorModeTransition editorModeTransition;
        readonly AssetImportMonitor assetImportMonitor;
        readonly UnityTestRunMonitor testRunMonitor;
        // connection liveness checks need lock-free reads without touching mutable operation objects
        ClientWorkSnapshot snapshot = ClientWorkSnapshot.Empty;
        PendingOperationState? activeOperation => schedule.Exclusive;
        EditorResultCache pendingResults = new();
        int pumpRequested;
        bool reloading;

        internal CommandScheduler()
            : this(ConduitConnection.TrySendCommandStartedAsync, ConduitConnection.TrySendResultAsync,
                ExecuteCodeTool.ExecuteAsync, ConduitConnection.IsClientConnected) { }

        internal CommandScheduler(
            Func<int, string, string?, Task<bool>> sendStarted,
            Func<int, string, BridgeCommandResult, string?, Task<bool>> sendResult,
            Func<PendingOperationState, CancellationToken, Task<BridgeCommandResult>> executeSnippet,
            Func<int, bool> isClientConnected)
        {
            this.sendStarted = sendStarted;
            this.sendResult = sendResult;
            this.executeSnippet = executeSnippet;
            this.isClientConnected = isClientConnected;
            editorModeTransition = new(CompleteCurrentAsync);
            assetImportMonitor = new(CompleteCurrentAsync, ConduitConnection.ReportCompilationErrors);
            testRunMonitor = new(logCapture, CompleteCurrentAsync, CheckpointTestCompletion);
        }

        internal string? ActiveCommandType => Volatile.Read(ref snapshot).ActiveCommandType;

        internal bool HasOutstandingWork
            => !pendingEvents.IsEmpty || !pendingMainThreadActions.IsEmpty || Volatile.Read(ref snapshot).HasOutstandingWork;

        internal void Initialize()
        {
            RestorePendingResults();
            testRunMonitor.EnsureCallbacksRegistered();
            // Unity can finish a test run after domain reload before the client reconnects
            if (OperationPersistence.RestoreActiveOperation() is { TestRunGuid: { Length: > 0 } } testRun)
                RestoreSession(testRun);
        }

        internal void RestorePendingResults()
        {
            pendingResults = OperationPersistence.TakePendingResults();
            UpdateSnapshot();
        }

        internal bool IsTestRunnerActive() => testRunMonitor.IsAnyTestRunActive();

        internal string? GetActiveTestRunMode() => testRunMonitor.GetActiveTestRunMode();

        internal bool HasOutstandingClientWork(int clientId)
            => Volatile.Read(ref snapshot).HasOutstandingClientWork(clientId);

        internal bool HasReconnectableWorkForAnyClient()
            => Volatile.Read(ref snapshot).HasReconnectableWorkForAnyClient();

        internal void EnqueueConnected()
        {
            pendingEvents.Enqueue(SchedulerEvent.Connected());
            Volatile.Write(ref pumpRequested, 1);
            EditorWake.Signal();
        }

        internal void EnqueueIncomingCommand(int clientId, BridgeMessage message)
        {
            pendingEvents.Enqueue(SchedulerEvent.Command(clientId, message));
            Volatile.Write(ref pumpRequested, 1);
        }

        internal bool AcceptIncomingSnippet(int clientId, BridgeMessage message)
        {
            var id = message.request_id!;
            var cancellation = message.command?.command_type == BridgeCommandTypes.ExecuteCode
                ? snippetCancellations.GetOrAdd(id, _ => new(clientId))
                : snippetCancellations.TryGetValue(id, out var existing) ? existing : null;
            if (cancellation == null)
                return true;

            if (message.message_type == BridgeMessageTypes.CancelCommand)
                return cancellation.Request(clientId);
            if (message.command != null && message.command.command_type != BridgeCommandTypes.ExecuteCode
                || !cancellation.TryAttach(clientId, isClientConnected))
            {
                _ = sendResult(clientId, id, BridgeCommandResult.Error("Snippet request belongs to another live connection."), BridgeCommandTypes.ExecuteCode);
                return false;
            }
            return true;
        }

        internal void EnqueueClientDisconnected(int clientId)
        {
            pendingEvents.Enqueue(SchedulerEvent.Disconnected(clientId));
            Volatile.Write(ref pumpRequested, 1);
            EditorWake.Signal();
        }

        internal void Pump()
        {
            if (reloading || Volatile.Read(ref pumpRequested) == 0)
                return;
            if (Interlocked.Exchange(ref pumpRequested, 0) == 0)
                return;

            while (pendingEvents.TryDequeue(out var schedulerEvent))
                ProcessEvent(schedulerEvent);

            while (pendingMainThreadActions.TryDequeue(out var action))
                action();

            PumpQueuedCommands();
        }

        Task CompleteCurrentAsync(BridgeCommandResult result)
        {
            var operation = activeOperation;
            if (operation == null)
                return Task.CompletedTask;

            FinishOperation(operation, result);
            return PublishResultAsync(operation, result);
        }

        internal void PrepareForAssemblyReload()
        {
            reloading = true;
            for (var index = schedule.Operations.Count - 1; index >= 0; index--)
            {
                var operation = schedule.Operations[index];
                if (operation == activeOperation && OperationPersistence.CanRestore(operation.Kind))
                {
                    if (BridgeCommandKinds.IsTest(operation.Kind))
                        logCapture.SaveBeforeReload();
                    if (operation.Timings is { } timings)
                    {
                        // the monotonic clock survives a domain reload in the same Editor process
                        timings.reload = System.Diagnostics.Stopwatch.GetTimestamp();
                        OperationPersistence.SaveActiveOperation(operation, operation.Kind);
                    }
                    continue;
                }

                var diagnostic = ConduitToolRunner.BuildAssemblyReloadInterruptionDiagnostic(operation.CommandType);
                var result = BridgeCommandResult.Error(diagnostic);
                FinishOperation(operation, result);
                RememberResult(operation, result);
                ConduitDiagnostics.Warn(diagnostic);
            }
            OperationPersistence.SavePendingResults(pendingResults);
        }

        readonly struct SchedulerEvent
        {
            internal readonly SchedulerEventKind Kind;
            internal readonly int ClientId;
            internal readonly BridgeMessage? Message;

            SchedulerEvent(SchedulerEventKind kind, int clientId, BridgeMessage? message)
            {
                Kind = kind;
                ClientId = clientId;
                Message = message;
            }

            internal static SchedulerEvent Connected()
                => new(SchedulerEventKind.Connected, 0, null);

            internal static SchedulerEvent Command(int clientId, BridgeMessage message)
                => new(SchedulerEventKind.Command, clientId, message);

            internal static SchedulerEvent Disconnected(int clientId)
                => new(SchedulerEventKind.Disconnected, clientId, null);
        }

        enum SchedulerEventKind : byte
        {
            Connected,
            Command,
            Disconnected,
        }
    }
}
