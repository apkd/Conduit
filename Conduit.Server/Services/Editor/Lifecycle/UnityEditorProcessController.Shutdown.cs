using System.Diagnostics;
using System.Text;

namespace Conduit;

public sealed partial class UnityEditorProcessController
{
    async Task<(BridgeProjectHandshake? Session, UnityPingSnapshot? Status, ToolExecutionResult? Dirty, string? Notes)> CheckRestartStateAsync(
        string projectPath, int? processIdHint, CancellationToken ct)
    {
        var dialogs = new UnityDialogs(() => processIdHint);
        var statusRequest = bridgeClient.ExecuteCommandAsync(
            projectPath,
            BridgeIdentifiers.CreateRequestId(),
            new() { CommandType = BridgeCommandTypes.Status, Args = [BridgeContract.UnsavedAssetsArgument] },
            UnityToolTimeouts.StatusCommand,
            processIdHint,
            ct
        );
        await dialogs.AnswerWhileAsync(statusRequest);
        var pingExecution = await statusRequest;

        if (pingExecution.Result?.Outcome != ToolOutcome.Success
            || string.IsNullOrWhiteSpace(pingExecution.Result.ReturnValue)
            || !UnityPingSnapshotParser.TryParse(pingExecution.Result.ReturnValue, out var pingSnapshot))
            return (null, null, null, dialogs.Report ?? pingExecution.Result?.Diagnostic);
        if (pingSnapshot.DirtyScenes.Length == 0)
            return (pingExecution.Handshake, pingSnapshot, null, dialogs.Report);

        var builder = new StringBuilder();
        if (dialogs.Report is { } closed)
            builder.AppendLine(closed);
        builder.AppendLine("Cannot run 'restart' while scenes have unsaved changes.");
        builder.AppendLine("Dirty scenes:");
        foreach (var dirtyScene in pingSnapshot.DirtyScenes)
            builder.AppendLine("- " + dirtyScene);

        builder.Append("Use '");
        builder.Append(BridgeCommandTypes.SaveScenes);
        builder.Append("' to save them or '");
        builder.Append(BridgeCommandTypes.DiscardScenes);
        builder.Append("' to discard them.");
        return (pingExecution.Handshake, pingSnapshot, ToolExecutionResult.DirtyScene(builder.ToTrimmedString()), null);
    }

    static ToolExecutionResult ResponsivePrompt(UnityEditorProcessRuntimeInfo editor, UnityPingSnapshot? status, string? notes)
    {
        var builder = new StringBuilder();
        if (notes != null)
            builder.AppendLine(notes);
        builder.AppendLine($"The Unity Editor is responsive (pid={editor.ProcessId}). For code changes, use unity.refresh_asset_database.");
        if (status != null)
        {
            List<string> work = [];
            if (status.ActiveCommandType is { Length: > 0 } command)
                work.Add($"'{command}'");
            else if (status.IsTestRunnerActive)
                work.Add($"{status.ActiveTestMode} tests".Trim());
            if (status.EditorMode == "play mode")
                work.Add("Play Mode");
            if (status.IsCompiling)
                work.Add("script compilation");
            if (status.IsUpdating)
                work.Add("an asset import");
            if (status.RecordingStatusLine is { Length: > 0 })
                work.Add("a recording");
            if (work.Count > 0)
                builder.AppendLine($"A restart would interrupt {string.Join(", ", work)}.");
            if (status.UnsavedAssets.Length > 0)
            {
                builder.AppendLine("Unity would save these edited assets when it quits:");
                foreach (var asset in status.UnsavedAssets)
                    builder.AppendLine("- " + asset);
            }
        }
        return new()
        {
            Outcome = ToolOutcome.Success,
            ReturnValue = builder.Append(RepeatInstruction).ToString(),
            RestartPrompt = new(new(editor)),
        };
    }

    ToolExecutionResult UnresponsivePrompt(string projectPath, UnityEditorProcessRuntimeInfo editor, string logPath, string? busy)
    {
        if (environmentInspector.ReadReloadDuration(projectPath) is { } reload)
            busy = $"Unity has been reloading scripts for {reload.TotalSeconds:0} seconds.";
        busy ??= $"It did not answer within {UnityToolTimeouts.StatusCommand.TotalSeconds:0} seconds, so it may be importing, building or running a snippet.";
        var commands = projectRegistry.GetOrAddProject(projectPath).ActiveCommandTypes;
        var waiting = commands.Length == 0 ? "" : $" Conduit is waiting for {string.Join(", ", commands.Select(type => $"'{type}'"))}.";
        return new()
        {
            Outcome = ToolOutcome.NotConnected,
            Diagnostic = EditorLogProgress.Report(
                projectPath,
                $"The Unity Editor is running (pid={editor.ProcessId}). {busy}{waiting}"
                + $" A restart would kill it. Conduit could not check for unsaved scenes, prefabs or assets, which would be lost. {RepeatInstruction}",
                logPath
            ),
            RestartPrompt = new(new(editor, Unresponsive: true)),
        };
    }

    async Task<ToolExecutionResult?> TryTerminateExistingEditorAsync(
        string projectPath,
        Process process,
        UnityEditorProcessRuntimeInfo editor,
        BridgeProjectHandshake? checkedSession,
        StringBuilder builder,
        CancellationToken ct
    )
    {
        if (process.HasExited)
            return null;

        var grace = UnityToolTimeouts.RestartShutdownGracePeriod;
        var started = clock.GetTimestamp();
        var requested = OperatingSystem.IsWindows() && process.CloseMainWindow();
        // CloseMainWindow is a no-op on Unix. Only the session that reported clean scenes may quit.
        if (OperatingSystem.IsLinux() && checkedSession != null)
        {
            if (string.IsNullOrEmpty(checkedSession.SessionInstanceId))
                return ToolExecutionResult.NotConnected(projectPath, "Cannot verify the Unity session for graceful shutdown.");

            var close = await bridgeClient.ExecuteCommandAsync(
                projectPath,
                BridgeIdentifiers.CreateRequestId(),
                new() { CommandType = BridgeCommandTypes.Restart },
                grace,
                process.Id,
                ct,
                expectedSessionId: checkedSession.SessionInstanceId
            );
            if (close.Result is { Outcome: not ToolOutcome.Success } refused)
                return refused;
            if (close.FailureKind == BridgeRuntimeFailureKind.SessionChanged)
                return ToolExecutionResult.NotConnected(projectPath, "The Unity session changed before shutdown. The Editor was not stopped.");
            if (!close.CommandSent || close.FailureKind == BridgeRuntimeFailureKind.StartAckDisconnected)
                return ToolExecutionResult.NotConnected(projectPath,
                    "Unity did not acknowledge the quit request. Conduit did not force a restart.");

            requested = true;
        }

        if (requested)
        {
            // Unity tears down the bridge during quitting, before the OS releases the process.
            if (await WaitForExitAsync(process, grace - clock.GetElapsedTime(started), ct))
            {
                builder.AppendLine("Graceful shutdown succeeded.");
                return null;
            }
            builder.AppendLine($"Graceful shutdown did not complete within {grace.TotalSeconds:0} seconds.");
        }
        else
            builder.AppendLine("A graceful shutdown request was unavailable.");

        using var current = environmentInspector.FindRestartProcess(environmentInspector.Inspect(projectPath), checkedSession);
        if (current?.Id != process.Id
            || environmentInspector.TryReadProcessRuntime(process.Id) != editor
            || checkedSession != null && bridgeClient.TryGetLiveHandshake(projectPath, out var live)
                && live?.SessionInstanceId != checkedSession.SessionInstanceId)
            // the Editor can also finish quitting just after the wait
            return await WaitForExitAsync(process, TimeSpan.FromSeconds(2), ct) ? null
                : ToolExecutionResult.NotConnected(projectPath, "The Unity Editor changed during shutdown. Conduit did not force a restart.");

        ct.ThrowIfCancellationRequested();
        builder.AppendLine("Force stopping the Unity Editor.");
        try
        {
            // a Linux child may have started an independent Editor. drain only
            // verified fork copies after the original Editor exits.
            process.Kill(entireProcessTree: !OperatingSystem.IsLinux());
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            return null;
        }

        var killWait = UnityToolTimeouts.RestartShutdownKillWait;
        if (await WaitForExitAsync(process, killWait, ct))
        {
            builder.AppendLine("Force kill succeeded.");
            return null;
        }

        builder.AppendLine($"Force kill did not terminate the Editor within {killWait.TotalSeconds:0} seconds.");
        return ToolExecutionResult.Timeout(killWait, builder.ToTrimmedString());
    }

    async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout, CancellationToken ct)
    {
        if (timeout <= TimeSpan.Zero)
            return process.HasExited;

        using var deadline = new CancellationTokenSource(timeout, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            await process.WaitForExitAsync(wait.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return process.HasExited;
        }
    }

    internal static bool HasExited(Process? process)
    {
        if (process is null)
            return false;

        try
        {
            return process.HasExited;
        }
        catch
        {
            return true;
        }
    }
}
