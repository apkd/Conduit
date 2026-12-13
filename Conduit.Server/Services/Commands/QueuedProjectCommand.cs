namespace Conduit;

sealed class QueuedProjectCommand(
    ProjectSession session,
    BridgeCommand command,
    CancellationToken requestCancellation,
    Action? settled = null,
    Action? onDispatch = null,
    OperationTiming? timing = null
)
{
    public ProjectSession Session { get; } = session;
    public BridgeCommand Command { get; } = command;
    public CancellationToken RequestCancellation { get; } = requestCancellation;
    internal OperationTiming? Timing { get; } = timing;
    internal TaskCompletionSource? Started { get; } = command.CommandType == BridgeCommandTypes.ExecuteCode
        ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
    public TaskCompletionSource<ToolExecutionResult> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void BeginDispatch() => onDispatch?.Invoke();

    // The caller can act on diagnostics now. Only the terminal result releases the project queue.
    internal void ReportCompilationErrors(string diagnostic)
    {
        Timing?.FirstError();
        Completion.TrySetResult(new()
        {
            Outcome = ToolOutcome.CompileError,
            Diagnostic = $"Unity is still finishing the refresh. More compilation errors may follow.\n\n{diagnostic}",
        });
    }

    public void SetResult(ToolExecutionResult result)
    {
        settled?.Invoke();
        Completion.TrySetResult(result);
    }
}
