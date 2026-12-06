namespace Conduit;

readonly record struct OperationKey(string Project, string Tool, string? Input = null, bool IncludeNames = false);

/// <summary>Bounds the caller's wait without interrupting the underlying Unity operation.</summary>
sealed class ClientOperationWaits(TimeSpan timeout, TimeProvider clock, CancellationToken stopping)
{
    static readonly TimeSpan retryWindow = TimeSpan.FromMinutes(2);
    readonly TimeSpan replyAfter = timeout - TimeSpan.FromSeconds(Math.Min(5, timeout.TotalSeconds / 2));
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
            if (op.Expires == null)
                retry = null;
            op.Expires = null;
            op.Waiters++;
        }

        bool partial = false;
        try
        {
            while (true)
            {
                var work = op.Work;
                var remaining = replyAfter - clock.GetElapsedTime(began);
                ToolExecutionResult result;
                try { result = await work.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, clock, caller); }
                catch (TimeoutException)
                {
                    if (!work.IsCompleted)
                    {
                        partial = true;
                        return ToolExecutionResult.Success("", $"{op.Describe()}\nCall unity.{key.Tool} again with the same arguments to continue waiting.");
                    }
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
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            if (cancelWork)
                await op.Lifetime.CancelAsync();
            throw;
        }
        finally
        {
            lock (gate)
            {
                if (!partial && op.Work.IsCompleted && operations.GetValueOrDefault(key) == op)
                    operations.Remove(key);
                if (--op.Waiters == 0)
                {
                    if (partial && operations.GetValueOrDefault(key) == op)
                    {
                        op.Expires = clock.GetUtcNow() + retryWindow;
                        _ = ExpireAsync(key, op, op.Expires.Value);
                    }
                    else
                        Remove(key, op);
                }
            }
        }
        // Reserve queue order before another tool can arrive; capture synchronous factory failures as tasks.
        async Task<ToolExecutionResult> StartAsync(CancellationToken token) => await start(token);
    }

    async Task ExpireAsync(OperationKey key, Operation op, DateTimeOffset expires)
    {
        await Task.Delay(retryWindow, clock);
        lock (gate)
            if (op.Expires == expires)
                Remove(key, op);
    }

    void Remove(OperationKey key, Operation op)
    {
        op.Expires = null;
        if (operations.GetValueOrDefault(key) == op)
            operations.Remove(key);
        _ = op.Work.ContinueWith(task =>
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
        internal DateTimeOffset? Expires;
    }
}
