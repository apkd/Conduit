#nullable enable

using System;
using System.Threading.Tasks;

namespace Conduit
{
    sealed partial class CommandScheduler
    {
        Task ExecuteImmediateAsync(int clientId, string requestId, BridgeCommand command, long usageStartedUtcTicks)
        {
            var backgroundLogs = command.include_background_logs ? BridgeLogs.TakeBackground() : null;
            BridgeCommandResult result;
            try
            {
                result = command.command_type switch
                {
                    BridgeCommandTypes.Restart => isClientConnected(clientId) ? RestartTool.RequestExit() : BridgeCommandResult.RequestCancelled(),
                    BridgeCommandTypes.CompilationReferences => CompilationReferencesTool.GetManifest(),
                    BridgeCommandTypes.AssemblyBlob => CompilationReferencesTool.GetAssemblyBlobs(command.args),
                    _ => BridgeCommandResult.Success(StatusTool.Status(Array.IndexOf(command.args, BridgeContract.UnsavedAssetsArgument) >= 0)),
                };
            }
            catch (Exception exception)
            {
                result = BridgeCommandResult.FromException(exception);
            }

            result.background_logs = backgroundLogs;
            ConduitToolUsage.CompleteCall(command.command_type, usageStartedUtcTicks);
            return sendResult(clientId, requestId, result, command.command_type);
        }

        Task ExecuteGetDependenciesAsync(PendingOperationState operation)
            => ExecuteCommandAsync(() => AssetReferencesTool.GetDependencies(operation.Target ?? string.Empty));

        Task ExecuteScreenshotAsync(PendingOperationState operation)
#if MODULE_IMAGECONVERSION && MODULE_SCREENCAPTURE
            => ExecuteCommandAsync(() => ScreenshotTool.CaptureAsync(operation.Target ?? string.Empty));
#else
            => CompleteCurrentAsync(
                new()
                {
                    outcome = ToolOutcome.Exception,
                    diagnostic = ScreenshotTool.ModuleUnavailableDiagnostic,
                }
            );
#endif

        Task ExecuteFindReferencesToAsync(PendingOperationState operation)
            => ExecuteCommandAsync(() => AssetReferencesTool.FindReferencesTo(operation.Target ?? string.Empty, operation.RebuildCache));

        Task ExecuteFindMissingScriptsAsync(PendingOperationState operation)
            => ExecuteCommandAsync(() => FindMissingScriptsTool.FindMissingScriptsAsync(operation.Target ?? string.Empty));

        Task ExecuteShowAsync(PendingOperationState operation)
            => ExecuteCommandAsync(() => ShowTool.Show(operation.Target ?? string.Empty));

        Task ExecuteSearchAsync(PendingOperationState operation)
            => ExecuteCommandAsync(() => ConduitSearchUtility.Search(operation.Target ?? string.Empty));

        Task ExecuteToJsonAsync(PendingOperationState operation)
            => ExecuteCommandAsync(() => ConduitObjectJsonUtility.ToJson(operation.Target ?? string.Empty));

        Task ExecuteFromJsonOverwriteAsync(PendingOperationState operation)
            => ExecuteCommandAsync(() => ConduitObjectJsonUtility.FromJsonOverwrite(operation.Target ?? string.Empty, operation.Snippet ?? string.Empty));

        Task ExecuteSaveScenesAsync(PendingOperationState operation)
            => ExecuteCommandAsync(() => ConduitSceneCommandUtility.SaveScenes(operation.Target));

        Task ExecuteDiscardScenesAsync(PendingOperationState operation)
            => ExecuteCommandAsync(() => ConduitSceneCommandUtility.DiscardScenes(operation.Target));

        Task ExecuteDetourAsync(PendingOperationState operation)
            => CompleteCurrentAsync(DetourTool.Execute(operation));

        Task ExecuteViewBurstAsmAsync(PendingOperationState operation)
        {
            BridgeCommandResult result;
            try
            {
                result = ViewBurstAsmTool.ViewBurstAsm(operation.Target ?? string.Empty, operation.Args);
            }
            catch (Exception exception)
            {
                result = BridgeCommandResult.FromException(exception);
            }

            return CompleteCurrentAsync(result);
        }

        Task ExecuteProjectSettingsAsync(PendingOperationState operation)
            => ExecuteCommandAsync(() => ProjectSettingsTool.Execute(operation));

        async Task ExecuteProfilerRecordAsync(PendingOperationState operation)
        {
            try
            {
                await CompleteCurrentAsync(await ProfilerTool.RecordAsync(operation.Args));
            }
            catch (Exception exception)
            {
                await CompleteCurrentAsync(BridgeCommandResult.FromException(exception));
            }
        }

        Task ExecuteProfilerOverviewAsync(PendingOperationState operation)
        {
            BridgeCommandResult result;
            try
            {
                result = ProfilerTool.Overview(operation.Args);
            }
            catch (Exception exception)
            {
                result = BridgeCommandResult.FromException(exception);
            }

            return CompleteCurrentAsync(result);
        }

        Task ExecuteProfilerBrowseAsync(PendingOperationState operation)
        {
            BridgeCommandResult result;
            try
            {
                result = ProfilerTool.Browse(operation.Args);
            }
            catch (Exception exception)
            {
                result = BridgeCommandResult.FromException(exception);
            }

            return CompleteCurrentAsync(result);
        }

        Task ExecuteProfilerHasMarkerAsync(PendingOperationState operation)
        {
            BridgeCommandResult result;
            try
            {
                var markerName = operation.Args.Length > 0
                    ? operation.Args[0]
                    : string.Empty;
                result = BridgeCommandResult.Success(
                    ProfilerTool.HasMarker(markerName) ? "true" : "false"
                );
            }
            catch (Exception exception)
            {
                result = BridgeCommandResult.FromException(exception);
            }

            return CompleteCurrentAsync(result);
        }

        Task ExecuteCommandAsync(Func<string> getResult)
        {
            BridgeCommandResult result;
            try
            {
                result = BridgeCommandResult.Success(getResult());
            }
            catch (Exception exception)
            {
                result = BridgeCommandResult.FromException(exception);
            }

            return CompleteCurrentAsync(result);
        }

        async Task ExecuteCommandAsync(Func<Task<string>> getResult)
        {
            try
            {
                await CompleteCurrentAsync(BridgeCommandResult.Success(await getResult()));
            }
            catch (Exception exception)
            {
                await CompleteCurrentAsync(BridgeCommandResult.FromException(exception));
            }
        }

    }
}
