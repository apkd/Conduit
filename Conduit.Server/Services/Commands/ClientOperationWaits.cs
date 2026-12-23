namespace Conduit;

readonly record struct OperationKey(string Project, string Tool, string? Input = null, bool IncludeNames = false);

/// <summary>Bounds the caller's wait without interrupting the underlying Unity operation.</summary>
sealed class ClientOperationWaits(TimeSpan timeout, TimeProvider clock, CancellationToken stopping)
{
    static readonly TimeSpan retryWindow = TimeSpan.FromMinutes(2);
    internal TimeSpan ReplyAfter { get; } = GetReplyTime(timeout);
    internal static TimeSpan GetReplyTime(TimeSpan timeout) => timeout - TimeSpan.FromSeconds(Math.Min(5, timeout.TotalSeconds / 2));
    readonly Dictionary<OperationKey, Operation> operations = [];
    readonly Lock gate = new();

    internal async Task<ToolExecutionResult> RunAsync(
        OperationKey key, Func<CancellationToken, Task<ToolExecutionResult>> start, Func<string> describe,
        CancellationToken caller, bool cancelWork = false, Func<ToolExecutionResult, bool>? retry = null)
    {
        caller.ThrowIfCancellationRequested();
        long began = clock.GetTimestamp();
        Operation op;
        lock (gate)
        {
            if (!operations.TryGetValue(key, out op!) || op.Expires <= clock.GetUtcNow())
            {
                if (op != null)
                    Remove(key, op);
                var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                op = new(StartAsync(lifetime.Token), lifetime, describe);
                operations.Add(key, op);
            }
            if (op.PromisedReplies > 0)
                op.PromisedReplies--;
            else
                retry = null;
            op.Expires = null;
            op.Waiters++;
        }

        try
        {
            while (true)
            {
                var work = op.Work;
                var remaining = ReplyAfter - clock.GetElapsedTime(began);
                ToolExecutionResult result;
                try { result = await work.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, clock, caller); }
                catch (TimeoutException)
                {
                    bool running;
                    lock (gate)
                        // the description takes a while. without the promise, another waiter could remove the operation meanwhile.
                        if (running = !work.IsCompleted)
                            op.PromisedReplies++;
                    if (running)
                        return ToolExecutionResult.Success("", $"{op.Describe()}\nCall unity.{key.Tool} again with the same arguments to continue waiting.");
                    result = await work;
                }
                if (retry?.Invoke(result) != true)
                    return result;
                lock (gate)
                    if (op.Work == work)
                        op.Work = StartAsync(op.Lifetime.Token);
                retry = null;
            }
        }
        finally
        {
            Task? cancellation = null;
            lock (gate)
            {
                bool last = --op.Waiters == 0;
                if (op.PromisedReplies > 0)
                {
                    if (last)
                        ExpireWhenSettled(key, op);
                }
                else if (last)
                {
                    if (cancelWork && caller.IsCancellationRequested && !op.Work.IsCompleted)
                        cancellation = op.Lifetime.CancelAsync();
                    Remove(key, op, cancellation);
                }
                else if (op.Work.IsCompleted && operations.GetValueOrDefault(key) == op)
                    operations.Remove(key); // the remaining waiters already have their result
            }
            if (cancellation != null)
                await cancellation;
        }
        // Reserve queue order before another tool can arrive; capture synchronous factory failures as tasks.
        async Task<ToolExecutionResult> StartAsync(CancellationToken token) => await start(token);
    }

    /// <summary>Gives promised replies a collection window that starts when the work settles, even if nobody is polling.</summary>
    void ExpireWhenSettled(OperationKey key, Operation op) =>
        _ = op.Work.ContinueWith(_ =>
        {
            lock (gate)
                if (op is { Waiters: 0, Expires: null, Work.IsCompleted: true } && operations.GetValueOrDefault(key) == op)
                {
                    op.Expires = clock.GetUtcNow() + retryWindow;
                    _ = ExpireAsync(key, op, op.Expires.Value);
                }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    async Task ExpireAsync(OperationKey key, Operation op, DateTimeOffset expires)
    {
        await Task.Delay(retryWindow, clock);
        lock (gate)
            if (op.Expires == expires)
                Remove(key, op);
    }

    void Remove(OperationKey key, Operation op, Task? cancellation = null)
    {
        op.Expires = null;
        if (operations.GetValueOrDefault(key) == op)
            operations.Remove(key);
        var settled = cancellation == null ? op.Work : Task.WhenAll(op.Work, cancellation);
        _ = settled.ContinueWith(task =>
        {
            _ = task.Exception;
            op.Lifetime.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    sealed class Operation(Task<ToolExecutionResult> work, CancellationTokenSource lifetime, Func<string> describe)
    {
        internal Task<ToolExecutionResult> Work = work;
        internal readonly CancellationTokenSource Lifetime = lifetime;
        internal readonly Func<string> Describe = describe;
        internal int Waiters;
        /// <summary>Callers that were told to repeat their call and have not done so yet.</summary>
        internal int PromisedReplies;
        internal DateTimeOffset? Expires;
    }
}
