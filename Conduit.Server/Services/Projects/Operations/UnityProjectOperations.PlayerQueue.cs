using System;
using CT = System.Threading.CancellationToken;

namespace Conduit;

public sealed partial class UnityProjectOperations
{
    async Task<ToolExecutionResult?> ExecutePlayerCommandAsync(
        QueuedProjectCommand queuedCommand,
        string requestId,
        BridgeCommand command,
        string? expectedSessionId,
        CT ct)
    {
        var kind = BridgeCommandKinds.Parse(command.CommandType);
        var timeout = UnityToolTimeouts.ForCommand(kind);
        var execution = await bridgeClient.ExecuteCommandAsync(
            queuedCommand.Session.ProjectPath, requestId, command, timeout, processIdHint: null, ct,
            queuedCommand.RequestCancellation,
            admitted: queuedCommand.Started, expectedSessionId: expectedSessionId, timing: queuedCommand.Timing
        );
        if (execution.FailureKind == BridgeRuntimeFailureKind.SessionChanged)
            return null;

        queuedCommand.Session.MarkReachable(execution.Handshake is { IsPlayer: true }
                                            && execution.FailureKind != BridgeRuntimeFailureKind.ProcessExited);
        var result = execution.Result ?? ToToolExecutionResult(queuedCommand.Session.ProjectPath, command.CommandType, execution, timeout);
        result = MaterializePlayerArtifacts(command.CommandType, result, execution.Artifacts);
        return command.CommandType == BridgeCommandTypes.Restart ? await CompletePlayerRestartAsync(result, ct) : result;
    }

    static ToolExecutionResult MaterializePlayerArtifacts(
        string commandType,
        ToolExecutionResult result,
        BridgeArtifact[] artifacts)
    {
        if (artifacts.Length == 0 || commandType != BridgeCommandTypes.Screenshot)
            return result;

        try
        {
            var artifact = artifacts[0];
            var directory = Path.Combine(
                Path.GetTempPath(),
                "conduit",
                "player-artifacts"
            );
            Directory.CreateDirectory(directory);
            var extension = Path.GetExtension(artifact.Name);
            var fileName = artifact.Sha256
                           + (string.IsNullOrWhiteSpace(extension) ? ".bin" : extension);
            var path = Path.Combine(directory, fileName);
            File.WriteAllBytes(path, artifact.ReadVerified());

            return new()
            {
                Outcome = result.Outcome,
                DisplayName = result.DisplayName,
                Logs = result.Logs,
                BackgroundLogs = result.BackgroundLogs,
                ReturnValue = $"Player image captured: {path}",
                Exception = result.Exception,
                Diagnostic = result.Diagnostic,
            };
        }
        catch (Exception exception)
        {
            return ToolExecutionResult.FromException(
                exception,
                result.Logs ?? string.Empty,
                "The player screenshot was received but could not be stored by the MCP server.",
                result.BackgroundLogs
            );
        }
    }
}
