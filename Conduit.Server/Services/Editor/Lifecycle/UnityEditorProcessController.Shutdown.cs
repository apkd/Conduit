using System.Diagnostics;
using System.Text;

namespace Conduit;

public sealed partial class UnityEditorProcessController
{
    async Task<(BridgeProjectHandshake? Session, ToolExecutionResult? Dirty)> CheckRestartStateAsync(
        string projectPath, int? processIdHint, CancellationToken ct)
    {
        var pingExecution = await bridgeClient.ExecuteCommandAsync(
            projectPath,
            BridgeIdentifiers.CreateRequestId(),
            new() { CommandType = BridgeCommandTypes.Status },
            UnityToolTimeouts.StatusCommand,
            processIdHint,
            ct
        );

        if (pingExecution.Result?.Outcome != ToolOutcome.Success
            || string.IsNullOrWhiteSpace(pingExecution.Result.ReturnValue)
            || !UnityPingSnapshotParser.TryParse(pingExecution.Result.ReturnValue, out var pingSnapshot))
            return (null, null);
        if (pingSnapshot.DirtyScenes.Length == 0)
            return (pingExecution.Handshake, null);

        var builder = new StringBuilder();
        builder.AppendLine("Cannot run 'restart' while scenes have unsaved changes.");
        builder.AppendLine("Dirty scenes:");
        foreach (var dirtyScene in pingSnapshot.DirtyScenes)
            builder.AppendLine("- " + dirtyScene);

        builder.Append("Use '");
        builder.Append(BridgeCommandTypes.SaveScenes);
        builder.Append("' to save them or '");
        builder.Append(BridgeCommandTypes.DiscardScenes);
        builder.Append("' to discard them.");
        return (pingExecution.Handshake, ToolExecutionResult.DirtyScene(builder.ToTrimmedString()));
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
            return ToolExecutionResult.NotConnected(projectPath, "The Unity Editor changed during shutdown. Conduit did not force a restart.");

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
