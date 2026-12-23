using CT = System.Threading.CancellationToken;

namespace Conduit;

public sealed partial class UnityProjectOperations
{
    static readonly TimeSpan hangingScriptMinimum = TimeSpan.FromSeconds(30);
    static readonly TimeSpan hangingScriptStopTimeout = TimeSpan.FromMinutes(1);

    /// <summary>Stops a script that hangs in Play Mode, after a confirmation. Returns null if there is none.</summary>
    async Task<ToolExecutionResult?> StopHangingScriptAsync(string projectPath, CT ct)
        => await ReadHangingScriptDurationAsync(projectPath, ct) == null ? null
            // an empty reply means that the script returned in the meantime
            : (await SendAsync(projectPath, BridgeCommandTypes.StopHangingScript, hangingScriptStopTimeout, ct)).Result is
                ({ Outcome: not ToolOutcome.Success } or { ReturnValue.Length: > 0 }) and var stopped
                ? stopped
                : null;

    /// <summary>Describes a script that has kept Unity's main thread busy for so long that it probably never returns.</summary>
    async Task<string?> DescribeHangingScriptAsync(string projectPath, CT ct)
        => bridgeClient.TryGetLiveHandshake(projectPath, out _)
           && await ReadHangingScriptDurationAsync(projectPath, ct) is { } duration && duration >= hangingScriptMinimum
            ? $"A script has kept Unity busy for {duration.TotalSeconds:0} seconds in Play Mode. "
              + "To stop the script and pause Play Mode, call `playmode` with `paused=true`."
            : null;

    async Task<TimeSpan?> ReadHangingScriptDurationAsync(string projectPath, CT ct)
        => await SendAsync(projectPath, BridgeCommandTypes.FindHangingScript, UnityToolTimeouts.StatusCommand, ct) is
            { Result: { Outcome: ToolOutcome.Success, ReturnValue: { } seconds } }
            ? TimeSpan.FromSeconds(int.Parse(seconds))
            : null;

    // Unity's bridge threads answer these commands. the project queue can be occupied by a command that waits for the script.
    Task<BridgeClientResult> SendAsync(string projectPath, string commandType, TimeSpan timeout, CT ct)
        => bridgeClient.ExecuteCommandAsync(
            projectPath, BridgeIdentifiers.CreateRequestId(), new() { CommandType = commandType }, timeout, processIdHint: null, ct);
}
