namespace Conduit;

readonly record struct PreparedDetour(
    BridgeCommand? Command,
    string? SessionInstanceId,
    ToolExecutionResult? Failure,
    string? Warning
)
{
    internal static PreparedDetour Succeeded(BridgeCommand command, string sessionInstanceId, string? warning = null) =>
        new(command, sessionInstanceId, null, warning);

    internal static PreparedDetour Failed(ToolExecutionResult failure) => new(null, null, failure, null);
}
