namespace Conduit;

sealed class ProjectCommandQueues(TimeProvider clock)
{
    readonly Lock gate = new();
    readonly Dictionary<string, Target> active = new(ProjectPathComparer.Instance);

    internal Task<ToolExecutionResult> EnqueueAsync(string path, ProjectSession? editor, BridgeCommand command,
        CancellationToken ct, Func<ProjectCommandQueue> createQueue, TimeSpan? dispatchTimeout = null,
        OperationTiming? timing = null)
    {
        Target target;
        lock (gate)
        {
            if (!active.TryGetValue(path, out target!))
                active.Add(path, target = new(editor ?? new(path), createQueue()));
            target.Outstanding++;
            return dispatchTimeout is { } timeout ? WaitForDispatchAsync(timeout) : Enqueue(ct);
        }

        Task<ToolExecutionResult> Enqueue(CancellationToken token, Action? onDispatch = null) =>
            target.Queue.EnqueueAsync(new(target.Session, command, token, Release, onDispatch, timing), token);

        async Task<ToolExecutionResult> WaitForDispatchAsync(TimeSpan timeout)
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var deadline = new CancellationTokenSource(timeout, clock);
            using var cutoff = deadline.Token.Register(request.Cancel);
            var result = await Enqueue(request.Token, cutoff.Dispose);
            return !ct.IsCancellationRequested && request.IsCancellationRequested && result.Outcome == ToolOutcome.Cancelled
                ? ToolExecutionResult.Timeout(timeout, $"`{command.CommandType}` waited {ConduitText.FormatDuration(timeout)} for earlier calls and did not start.")
                : result;
        }

        void Release()
        {
            // A cancelled caller can detach long before Unity actually finishes the work.
            lock (gate)
                if (--target.Outstanding == 0)
                {
                    active.Remove(path);
                    target.Queue.Close();
                }
        }
    }

    sealed class Target(ProjectSession session, ProjectCommandQueue queue)
    {
        internal ProjectSession Session { get; } = session;
        internal ProjectCommandQueue Queue { get; } = queue;
        internal int Outstanding;
    }
}
