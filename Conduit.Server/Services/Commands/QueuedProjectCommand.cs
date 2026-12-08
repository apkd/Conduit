namespace Conduit;

sealed class QueuedProjectCommand(
    ProjectSession session,
    BridgeCommand command,
    CancellationToken requestCancellation,
    Action? settled = null,
    Action? onDispatch = null
)
{
    public ProjectSession Session { get; } = session;
    public BridgeCommand Command { get; } = command;
    public CancellationToken RequestCancellation { get; } = requestCancellation;
    internal TaskCompletionSource? Started { get; } = command.CommandType == BridgeCommandTypes.ExecuteCode
        ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
    public TaskCompletionSource<ToolExecutionResult> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void BeginDispatch() => onDispatch?.Invoke();

    public void SetResult(ToolExecutionResult result)
    {
        settled?.Invoke();
        Completion.SetResult(result);
    }
}
