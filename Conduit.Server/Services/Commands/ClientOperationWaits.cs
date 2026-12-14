namespace Conduit;

readonly record struct OperationKey(string Project, string Tool, string? Input = null, bool IncludeNames = false);

/// <summary>Bounds the caller's wait without interrupting the underlying Unity operation.</summary>
sealed class ClientOperationWaits(TimeSpan timeout, TimeProvider clock, CancellationToken stopping)
{
    static readonly TimeSpan retryWindow = TimeSpan.FromMinutes(2);
    internal TimeSpan ReplyAfter { get; } = timeout - TimeSpan.FromSeconds(Math.Min(5, timeout.TotalSeconds / 2));
    readonly Dictionary<OperationKey, Operation> operations = [];
    readonly Lock gate = new();

    internal async Task<ToolExecutionResult> RunAsync(
        OperationKey key, Func<CancellationToken, Task<ToolExecutionResult>> start, Func<string> describe,
        CancellationToken caller, bool cancelWork = false, Func<ToolExecutionResult, bool>? retry = null)
    {
        caller.ThrowIfCancellationRequested();
        long began = clock.GetTimestamp();
        bool import = BridgeCommandKinds.IsAssetImport(BridgeCommandKinds.Parse(key.Tool));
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
                var remaining = ReplyAfter - clock.GetElapsedTime(began);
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
            if (cancelWork && !import)
                await op.Lifetime.CancelAsync();
            throw;
        }
        finally
        {
            Task? cancellation = null;
            lock (gate)
            {
                if (!partial && op.Work.IsCompleted && operations.GetValueOrDefault(key) == op)
                    operations.Remove(key);
                if (--op.Waiters == 0)
                {
                    if (partial && operations.GetValueOrDefault(key) == op)
                        Retain(key, op, import);
                    else
                    {
                        if (cancelWork && import && caller.IsCancellationRequested && !op.Work.IsCompleted)
                            cancellation = op.Lifetime.CancelAsync();
                        Remove(key, op, cancellation);
                    }
                }
            }
            if (cancellation != null)
                await cancellation;
        }
        // Reserve queue order before another tool can arrive; capture synchronous factory failures as tasks.
        async Task<ToolExecutionResult> StartAsync(CancellationToken token) => await start(token);
    }

    void Retain(OperationKey key, Operation op, bool import)
    {
        if (!import || op.Work.IsCompleted)
            ScheduleExpiry(key, op);
        else if (!op.WatchingCompletion)
        {
            // start the collection window when the import settles, even if nobody is polling.
            op.WatchingCompletion = true;
            _ = op.Work.ContinueWith(_ =>
            {
                lock (gate)
                    if (op.Waiters == 0 && op.Expires == null && operations.GetValueOrDefault(key) == op)
                        ScheduleExpiry(key, op);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    void ScheduleExpiry(OperationKey key, Operation op)
    {
        op.Expires = clock.GetUtcNow() + retryWindow;
        _ = ExpireAsync(key, op, op.Expires.Value);
    }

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
        internal bool WatchingCompletion;
        internal DateTimeOffset? Expires;
    }
}
