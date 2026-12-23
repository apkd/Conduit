#nullable enable

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace Conduit
{
    sealed partial class CommandScheduler
    {
        const double ReattachSeconds = 30;
        const double IgnoredCancellationSeconds = 5;

        // connection callbacks may arrive outside editor update; mutable scheduler state stays pump-owned
        readonly ConcurrentQueue<SchedulerEvent> pendingEvents = new();
        readonly ConcurrentQueue<Action> pendingMainThreadActions = new();
        readonly EditorCommandSchedule schedule = new();
        readonly ConcurrentDictionary<string, SnippetCancellation> snippetCancellations = new();
        readonly Func<int, string, string?, Task<bool>> sendStarted;
        readonly Func<int, string, BridgeCommandResult, string?, Task<bool>> sendResult;
        readonly Func<PendingOperationState, CancellationToken, Task<BridgeCommandResult>> executeSnippet;
        readonly Func<int, bool> isClientConnected;
        readonly Func<double> clock;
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
        double nextAbandonedCheck;

        internal CommandScheduler()
            : this(ConduitConnection.TrySendCommandStartedAsync, ConduitConnection.TrySendResultAsync,
                ExecuteCodeTool.ExecuteAsync, ConduitConnection.IsClientConnected) { }

        internal CommandScheduler(
            Func<int, string, string?, Task<bool>> sendStarted,
            Func<int, string, BridgeCommandResult, string?, Task<bool>> sendResult,
            Func<PendingOperationState, CancellationToken, Task<BridgeCommandResult>> executeSnippet,
            Func<int, bool> isClientConnected,
            Func<double>? clock = null)
        {
            this.sendStarted = sendStarted;
            this.sendResult = sendResult;
            this.executeSnippet = executeSnippet;
            this.isClientConnected = isClientConnected;
            this.clock = clock ?? new Func<double>(static () => EditorApplication.timeSinceStartup);
            editorModeTransition = new(CompleteCurrentAsync);
            assetImportMonitor = new(CompleteCurrentAsync, ConduitConnection.ReportCompilationErrors);
            testRunMonitor = new(logCapture, CompleteCurrentAsync, CheckpointTestCompletion);
        }

        internal string? ActiveCommandType => Volatile.Read(ref snapshot).ActiveCommandType;
        internal string RunningCommands => Volatile.Read(ref snapshot).RunningCommands;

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
            if (reloading)
                return;
            while (pendingEvents.TryDequeue(out var schedulerEvent))
                ProcessEvent(schedulerEvent);
            // the events come first, because a client can have come back while Unity was blocked
            if (schedule.Operations.Count > 0)
                EndAbandonedOperations();
            if (Volatile.Read(ref pumpRequested) == 0)
                return;
            if (Interlocked.Exchange(ref pumpRequested, 0) == 0)
                return;

            while (pendingMainThreadActions.TryDequeue(out var action))
                action();

            PumpQueuedCommands();
        }

        // a script reload also drops connections, but only for a moment. a client that stays away is gone.
        void EndAbandonedOperations()
        {
            var now = clock();
            if (now < nextAbandonedCheck)
                return;

            nextAbandonedCheck = now + 1;
            for (var index = schedule.Operations.Count - 1; index >= 0; index--)
            {
                var operation = schedule.Operations[index];
                var abandoned = operation.DetachedAt > 0 && now - operation.DetachedAt >= ReattachSeconds;
                if (!schedule.IsRunning(operation))
                {
                    if (!abandoned)
                        continue;
                    ConduitDiagnostics.Info($"Dropped a queued '{operation.CommandType}' because its client did not come back.");
                    FinishOperation(operation, BridgeCommandResult.RequestCancelled());
                }
                else if (operation.Cancellation is { } cancellation)
                {
                    if (abandoned)
                        cancellation.Request();
                    if (!cancellation.IsRequested)
                        continue;
                    if (operation.CancelledAt == 0)
                        operation.CancelledAt = now;
                    if (now - operation.CancelledAt >= IgnoredCancellationSeconds)
                        DetachSnippet(operation);
                }
            }
        }

        // a snippet that ignores its token must not hold back Play Mode, imports and tests
        void DetachSnippet(PendingOperationState operation)
        {
            ConduitDiagnostics.Warn($"Snippet {operation.DisplayName} was cancelled but is still running. Pass `ct` to its awaits, or reload scripts to stop it.");
            var result = new BridgeCommandResult
            {
                outcome = ToolOutcome.Cancelled,
                diagnostic = "The request was cancelled, but the snippet ignores its `ct` token and is still running.",
            };
            FinishOperation(operation, result);
            _ = PublishResultAsync(operation, result);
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
            // commands that arrived during this update are as unstarted as those in the queue
            while (pendingEvents.TryDequeue(out var schedulerEvent))
                ProcessEvent(schedulerEvent);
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

                if (!schedule.IsRunning(operation))
                {
                    var notStarted = BridgeCommandResult.Error(BridgeContract.NotStartedDiagnostic);
                    FinishOperation(operation, notStarted);
                    // the server repeats any other command as a whole. after an acknowledgement it only asks for the outcome of these.
                    if (operation.Kind is BridgeCommandKind.ExecuteCode or BridgeCommandKind.DiscardScenes or BridgeCommandKind.ProjectSettings
                        || BridgeCommandKinds.IsAssetImport(operation.Kind)
                        || BridgeCommandKinds.IsTest(operation.Kind))
                        RememberResult(operation, notStarted);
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
