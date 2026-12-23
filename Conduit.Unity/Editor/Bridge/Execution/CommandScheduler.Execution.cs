#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit
{
    sealed partial class CommandScheduler
    {
        async Task ExecuteAcceptedCommandAsync(PendingOperationState operation, BridgeCommandKind commandKind)
        {
            try
            {
                operation.BackgroundLogs = operation.IncludeBackgroundLogs ? BridgeLogs.TakeBackground() : null;
                logCapture.Start(commandKind);
                assetImportMonitor.ClearCompilerMessages();

                switch (commandKind)
                {
                    case BridgeCommandKind.PlayMode:
                    case BridgeCommandKind.EditMode:
                        editorModeTransition.Start(operation);
                        break;
                    case BridgeCommandKind.Screenshot:
                        await ExecuteScreenshotAsync(operation);
                        break;
                    case BridgeCommandKind.GetDependencies:
                        await ExecuteGetDependenciesAsync(operation);
                        break;
                    case BridgeCommandKind.FindReferencesTo:
                        await ExecuteFindReferencesToAsync(operation);
                        break;
                    case BridgeCommandKind.FindMissingScripts:
                        await ExecuteFindMissingScriptsAsync(operation);
                        break;
                    case BridgeCommandKind.Show:
                        await ExecuteShowAsync(operation);
                        break;
                    case BridgeCommandKind.Search:
                        await ExecuteSearchAsync(operation);
                        break;
                    case BridgeCommandKind.ToJson:
                        await ExecuteToJsonAsync(operation);
                        break;
                    case BridgeCommandKind.FromJsonOverwrite:
                        await ExecuteFromJsonOverwriteAsync(operation);
                        break;
                    case BridgeCommandKind.SaveScenes:
                        await ExecuteSaveScenesAsync(operation);
                        break;
                    case BridgeCommandKind.DiscardScenes:
                        await ExecuteDiscardScenesAsync(operation);
                        break;
                    case BridgeCommandKind.RefreshAssetDatabase:
                    case BridgeCommandKind.ReimportAssets:
                        assetImportMonitor.Start(operation, commandKind);
                        break;
                    case BridgeCommandKind.Detour:
                        await ExecuteDetourAsync(operation);
                        break;
                    case BridgeCommandKind.ViewBurstAsm:
                        await ExecuteViewBurstAsmAsync(operation);
                        break;
                    case BridgeCommandKind.ProjectSettings:
                        await ExecuteProjectSettingsAsync(operation);
                        break;
                    case BridgeCommandKind.RunTestsEditMode:
                    case BridgeCommandKind.RunTestsPlayMode:
                    case BridgeCommandKind.RunTestsPlayer:
                        testRunMonitor.Start(operation);
                        break;
                    case BridgeCommandKind.ProfilerRecord:
                        await ExecuteProfilerRecordAsync(operation);
                        break;
                    case BridgeCommandKind.ProfilerOverview:
                        await ExecuteProfilerOverviewAsync(operation);
                        break;
                    case BridgeCommandKind.ProfilerBrowse:
                        await ExecuteProfilerBrowseAsync(operation);
                        break;
                    case BridgeCommandKind.ProfilerHasMarker:
                        await ExecuteProfilerHasMarkerAsync(operation);
                        break;
                    default:
                        await CompleteCurrentAsync(
                            BridgeCommandResult.UnsupportedEditorTool(operation.CommandType)
                        );

                        break;
                }
            }
            catch (Exception exception)
            {
                ConduitDiagnostics.Error($"Unhandled exception while executing '{operation.CommandType}'.", exception);
                await CompleteUnhandledCommandExceptionAsync(operation, exception);
            }
        }

        async Task ExecuteSharedAsync(PendingOperationState operation)
        {
            BridgeCommandResult result;
            try
            {
                operation.BackgroundLogs = operation.IncludeBackgroundLogs ? BridgeLogs.TakeBackground() : null;
                if (operation.Kind == BridgeCommandKind.ExecuteCode)
                {
                    var cancellation = operation.Cancellation!;
                    operation.SnippetLogs = new();
                    operation.SnippetLogs.Start(operation.Kind);
                    if (cancellation.IsRequested)
                        result = BridgeCommandResult.RequestCancelled();
                    else
                    {
                        var execution = executeSnippet(operation, cancellation.Token);
                        if (!execution.IsCompleted)
                            EditorWake.SnippetSuspended();
                        result = await execution;
                    }
                }
                else
                    result = operation.Kind switch
                    {
                        BridgeCommandKind.Record => await RecordTool.ExecuteAsync(operation),
                        BridgeCommandKind.Reflect => ReflectionTool.Reflect(operation.Args),
                        BridgeCommandKind.ViewIl => ViewIlTool.Execute(operation.Target ?? string.Empty),
                        _ => BridgeCommandResult.UnsupportedEditorTool(operation.CommandType),
                    };
            }
            catch (OperationCanceledException) when (operation.Cancellation?.IsRequested == true)
            {
                result = BridgeCommandResult.RequestCancelled();
            }
            catch (Exception exception)
            {
                result = BridgeCommandResult.FromException(exception);
            }

            if (reloading || !schedule.IsRunning(operation))
                return;
            FinishOperation(operation, result);
            await PublishResultAsync(operation, result);
        }

        void ResumeRestoredOperation()
        {
            if (activeOperation is not { IsRestored: true } operation)
                return;

            operation.BackgroundLogs = operation.IncludeBackgroundLogs ? BridgeLogs.TakeBackground() : null;
            if (!BridgeCommandKinds.IsTest(operation.Kind))
                OperationPersistence.ClearPendingTestCompletion();

            // recovery observes editor-owned work already in progress instead of re-running side effects
            switch (operation.Kind)
            {
                case BridgeCommandKind.PlayMode:
                case BridgeCommandKind.EditMode:
                    logCapture.Start(operation.Kind);
                    editorModeTransition.Start(operation);
                    break;
                case BridgeCommandKind.RefreshAssetDatabase:
                case BridgeCommandKind.ReimportAssets:
                    logCapture.Start(operation.Kind);
                    assetImportMonitor.ResumeRestored(operation, operation.Kind);
                    break;
                case BridgeCommandKind.RunTestsEditMode:
                case BridgeCommandKind.RunTestsPlayMode:
                case BridgeCommandKind.RunTestsPlayer:
                    logCapture.Start(operation.Kind);
                    logCapture.RestoreAfterReload();
                    testRunMonitor.Observe(operation, RestorePendingTestCompletion(operation));
                    break;
                case BridgeCommandKind.ProjectSettings:
                    logCapture.Start(operation.Kind);
                    _ = ExecuteProjectSettingsAsync(operation);
                    break;
            }
        }

        BridgeCommandResult? RestorePendingTestCompletion(PendingOperationState operation)
        {
            var checkpoint = OperationPersistence.RestorePendingTestCompletion();
            if (checkpoint?.RequestID == operation.RequestID
                && checkpoint.CommandType == operation.CommandType)
                return checkpoint.Result;

            OperationPersistence.ClearPendingTestCompletion();
            return null;
        }

        async Task CompleteUnhandledCommandExceptionAsync(PendingOperationState operation, Exception exception)
        {
            try
            {
                await CompleteCurrentAsync(
                    new()
                    {
                        outcome = ToolOutcome.Exception,
                        exception = SafeToExceptionInfo(exception),
                        diagnostic = exception.Message,
                    }
                );
            }
            catch (Exception completionException)
            {
                ConduitDiagnostics.Error($"Failed to report unhandled exception for '{operation.CommandType}'.", completionException);
                AbandonActiveOperation(operation);
            }
        }

        void HandleClientDisconnected(int clientId)
        {
            for (var index = schedule.Operations.Count - 1; index >= 0; index--)
            {
                var operation = schedule.Operations[index];
                if (operation.ClientID != clientId)
                    continue;

                if (operation.Kind == BridgeCommandKind.DiscardScenes && operation != activeOperation)
                    WithdrawQueuedDiscard(operation);
                else
                {
                    operation.ClientID = 0;
                    operation.DetachedAt = clock();
                }
            }
            UpdateSnapshot();
        }

        PersistedPendingResultState WithdrawQueuedDiscard(PendingOperationState operation)
        {
            var result = BridgeCommandResult.RequestCancelled();
            FinishOperation(operation, result);
            return RememberResult(operation, result); // a v10 server may retry this ID after losing the connection
        }

        void AbandonActiveOperation(PendingOperationState operation)
        {
            if (!ReferenceEquals(activeOperation, operation))
                return;

            schedule.Remove(operation);
            logCapture.Stop();
            StopOperationHooks();
            OperationPersistence.ClearActiveOperation();
            UpdateSnapshot();
            PumpQueuedCommands();
        }

        void FinishOperation(PendingOperationState operation, BridgeCommandResult result)
        {
            result.timings = operation.Timings?.Finish();
            var exclusive = activeOperation == operation;
            var capture = exclusive ? logCapture : operation.SnippetLogs;
            schedule.Remove(operation);
            if (operation.Cancellation != null)
                ReleaseSnippetCancellation(operation.RequestID);

            result.diagnostic = BridgeExceptionFormatter.NormalizeDiagnostic(result.diagnostic, result.exception?.message);
            // the server recognizes some diagnostics by their ending
            if (result.outcome is ToolOutcome.Success or ToolOutcome.CompileError && ReplyNotes.Take() is { Length: > 0 } notes)
                result.diagnostic = string.IsNullOrEmpty(result.diagnostic) ? notes : $"{notes}\n\n{result.diagnostic}";
            bool diagnosticOnly = result.outcome is ToolOutcome.ImportError or ToolOutcome.NoTestsMatched;
            if (capture != null)
            {
                if (diagnosticOnly)
                    capture.DiscardOnCompletion();
                var logs = capture.Drain(operation.Kind, result.outcome, result.diagnostic, out var discardLogs);
                result.logs = discardLogs ? string.Empty : logs;
            }
            result.background_logs = diagnosticOnly ? null : operation.BackgroundLogs;

            if (exclusive && OperationPersistence.CanRestore(operation.Kind))
            {
                StopOperationHooks();
                OperationPersistence.ClearActiveOperation();
            }
            ConduitToolUsage.CompleteCall(
                operation.CommandType,
                operation.ToolUsageStartedUtcTicks
            );
            UpdateSnapshot();
            Volatile.Write(ref pumpRequested, 1);
        }

        void StopOperationHooks()
        {
            editorModeTransition.Stop();
            assetImportMonitor.Stop();
            testRunMonitor.Stop();
            OperationPersistence.ClearPendingTestCompletion();
            ConduitGameViewFocus.Restore();
            ConduitGameViewResolution.Project.RestoreIfInEditMode();
            ConduitGameViewAudio.RestoreIfInEditMode();
        }

        void CheckpointTestCompletion(BridgeCommandResult result)
        {
            if (activeOperation is not { } operation || !BridgeCommandKinds.IsTest(operation.Kind))
                return;

            OperationPersistence.SavePendingTestCompletion(
                new()
                {
                    RequestID = operation.RequestID,
                    CommandType = operation.CommandType,
                    Result = result,
                }
            );
        }

        BridgeExceptionInfo SafeToExceptionInfo(Exception exception)
        {
            try
            {
                return BridgeExceptionFormatter.ToInfo(exception);
            }
            catch (Exception formattingException)
            {
                ConduitDiagnostics.Error("Failed to convert command exception to bridge payload.", formattingException);
                return new()
                {
                    type = exception.GetType().Name,
                    message = exception.Message,
                };
            }
        }

        PersistedPendingResultState RememberResult(PendingOperationState operation, BridgeCommandResult result)
        {
            BridgeText.Escape(result); // JsonUtility cuts a string at its first NUL.
            var entry = new PersistedPendingResultState
            {
                RequestID = operation.RequestID,
                CommandType = operation.CommandType,
                Result = result,
            };
            pendingResults.Add(entry);
            UpdateSnapshot();
            return entry;
        }

        Task PublishResultAsync(PendingOperationState operation, BridgeCommandResult result)
            => SendResultAsync(operation.ClientID, RememberResult(operation, result));

        async Task SendResultAsync(int clientId, PersistedPendingResultState entry)
        {
            try
            {
                if (await sendResult(clientId, entry.RequestID, entry.Result, entry.CommandType).ConfigureAwait(false))
                    EnqueueMainThreadAction(() =>
                    {
                        pendingResults.MarkDelivered(entry);
                        UpdateSnapshot();
                    });
            }
            catch (Exception exception)
            {
                // Delivery cannot change a finished result or complete a different active operation.
                ConduitDiagnostics.Error($"Failed to deliver result for '{entry.RequestID}'.", exception);
            }
        }

        void ReleaseSnippetCancellation(string requestId)
        {
            if (snippetCancellations.TryRemove(requestId, out var cancellation))
                cancellation.Dispose();
        }

        void UpdateSnapshot()
            => Volatile.Write(ref snapshot, new(schedule, pendingResults.PendingResultExpiry));
    }
}
