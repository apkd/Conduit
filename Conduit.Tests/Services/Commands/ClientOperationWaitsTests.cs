using Clock = Microsoft.Extensions.Time.Testing.FakeTimeProvider;
using Microsoft.Extensions.Logging.Abstractions;

namespace Conduit;

[Timeout(15_000)]
public sealed class ClientOperationWaitsTests
{
    [Test]
    public async Task EarlyErrorsReleaseAttachedWaitersButNotTheProjectQueue(CancellationToken ct)
    {
        var clock = new Clock();
        var waits = new ClientOperationWaits(TimeSpan.FromSeconds(4), clock, ct);
        var queues = new ProjectCommandQueues(clock);
        var started = new TaskCompletionSource<QueuedProjectCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminal = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = new OperationKey("/project", BridgeCommandTypes.RefreshAssetDatabase);
        int created = 0, imports = 0;
        using var cancel = new CancellationTokenSource();

        var detached = Call(ct);
        var refresh = await started.Task.WaitAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(3));
        await Assert.That((await detached).ReturnValue).IsNotNullOrWhiteSpace();
        var attached = Call(ct);
        var concurrent = Call(ct);
        var cancelled = Call(cancel.Token);
        cancel.Cancel();
        await Assert.That(async () => await cancelled).Throws<OperationCanceledException>();

        refresh.ReportCompilationErrors("first batch");
        var first = await attached;
        await Assert.That(first.Outcome).IsEqualTo(ToolOutcome.CompileError);
        await Assert.That(await concurrent).IsSameReferenceAs(first);
        var corrected = Call(ct);
        await Assert.That(created).IsEqualTo(1);
        await Assert.That(corrected.IsCompleted).IsFalse();
        terminal.SetResult(new() { Outcome = ToolOutcome.CompileError, Diagnostic = "all errors" });
        await Assert.That((await corrected).Outcome).IsEqualTo(ToolOutcome.Success);
        await Assert.That(imports).IsEqualTo(2);

        Task<ToolExecutionResult> Call(CancellationToken token) => waits.RunAsync(key,
            work => queues.EnqueueAsync(key.Project, null, new() { CommandType = key.Tool }, work, CreateQueue),
            () => "Importing", token, cancelWork: true);

        ProjectCommandQueue CreateQueue()
        {
            created++;
            return new(NullLogger<ProjectCommandQueue>.Instance, (command, _) =>
            {
                imports++;
                return started.TrySetResult(command) ? terminal.Task : Task.FromResult(ToolExecutionResult.Success(""));
            }, ct);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PartialReplyDoesNotCancelOrRepeatWork(bool finishBeforeRetry, CancellationToken ct)
    {
        var clock = new Clock();
        var waits = new ClientOperationWaits(TimeSpan.FromSeconds(600), clock, ct);
        var finish = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        using var caller = new CancellationTokenSource();
        var first = Call(caller.Token);
        clock.Advance(TimeSpan.FromSeconds(594));
        await Assert.That(first.IsCompleted).IsFalse();
        clock.Advance(TimeSpan.FromSeconds(1));
        var partial = await first.WaitAsync(ct);
        await Assert.That(partial.ReturnValue!).Contains("continue waiting");
        caller.Cancel();

        var failure = ToolExecutionResult.NotConnected("project", "test player exited");
        if (finishBeforeRetry)
            finish.SetResult(failure);
        var second = Call(ct);
        finish.TrySetResult(failure);
        await Assert.That(await second).IsSameReferenceAs(failure);
        await Assert.That(starts).IsEqualTo(1);
        await Call(ct);
        await Assert.That(starts).IsEqualTo(2);

        Task<ToolExecutionResult> Call(CancellationToken token) => waits.RunAsync(new("project", "run_tests_player"),
            workToken => { Interlocked.Increment(ref starts); return finish.Task.WaitAsync(workToken); },
            () => "Running tests", token, cancelWork: true);
    }

    [Test]
    public async Task PromisedReplySurvivesAnotherWaiterThatGetsTheResult(CancellationToken ct)
    {
        var clock = new Clock();
        var waits = new ClientOperationWaits(TimeSpan.FromSeconds(600), clock, ct);
        var finish = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var describing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var described = new ManualResetEventSlim();
        int starts = 0;
        var promised = Call();
        clock.Advance(TimeSpan.FromSeconds(300));
        var other = Call();
        var timeout = Task.Run(() => clock.Advance(TimeSpan.FromSeconds(295)), ct);
        await describing.Task.WaitAsync(ct);

        var result = ToolExecutionResult.Success("", "all passed");
        finish.SetResult(result);
        await Assert.That(await other.WaitAsync(ct)).IsSameReferenceAs(result);
        described.Set();
        await timeout;
        await Assert.That((await promised.WaitAsync(ct)).ReturnValue!).Contains("continue waiting");

        await Assert.That(await Call()).IsSameReferenceAs(result);
        await Assert.That(starts).IsEqualTo(1);

        Task<ToolExecutionResult> Call() => waits.RunAsync(new("project", "run_tests_player"),
            _ => { Interlocked.Increment(ref starts); return finish.Task; },
            () => { describing.TrySetResult(); described.Wait(ct); return "Running tests"; }, ct);
    }

    [Test]
    [Arguments(BridgeCommandTypes.ReimportAssets, false)]
    [Arguments(BridgeCommandTypes.ReimportAssets, true)]
    [Arguments(BridgeCommandTypes.RunTestsEditMode, true)]
    public async Task SlowWorkSurvivesPollingGapsUntilItsResultExpires(string tool, bool collect, CancellationToken ct)
    {
        var clock = new Clock();
        var waits = new ClientOperationWaits(TimeSpan.FromSeconds(4), clock, ct);
        // Run completion inline so the clock advances only after the result is available.
        var finish = new TaskCompletionSource<ToolExecutionResult>();
        int starts = 0;
        var first = Call();
        clock.Advance(TimeSpan.FromSeconds(3));
        await Assert.That((await first).ReturnValue!).Contains("continue waiting");
        clock.Advance(TimeSpan.FromMinutes(3));
        var second = Call();
        clock.Advance(TimeSpan.FromSeconds(3));
        await Assert.That((await second).ReturnValue!).Contains("continue waiting");
        clock.Advance(TimeSpan.FromMinutes(3));
        finish.SetResult(ToolExecutionResult.Success("", "original result"));
        if (collect)
            await Assert.That((await Call()).ReturnValue).IsEqualTo("original result");
        else
            clock.Advance(TimeSpan.FromMinutes(3));

        await Assert.That((await Call()).ReturnValue).IsEqualTo("new result");
        await Assert.That(starts).IsEqualTo(2);

        Task<ToolExecutionResult> Call() => waits.RunAsync(new("project", tool, "Icon"),
            _ => ++starts == 1 ? finish.Task : Task.FromResult(ToolExecutionResult.Success("", "new result")),
            () => "Working", ct, cancelWork: true);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AnotherCallerCannotTakeAPromisedResult(bool otherCancels, CancellationToken ct)
    {
        var clock = new Clock();
        var waits = new ClientOperationWaits(TimeSpan.FromSeconds(10), clock, ct);
        var finish = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        int starts = 0;
        var promised = Call(ct);
        clock.Advance(TimeSpan.FromSeconds(4));
        var other = Call(cancel.Token);
        clock.Advance(TimeSpan.FromSeconds(2));
        await Assert.That((await promised).ReturnValue!).Contains("continue waiting");

        var result = ToolExecutionResult.Success("", "passed");
        if (otherCancels)
        {
            cancel.Cancel();
            await Assert.That(async () => await other).Throws<OperationCanceledException>();
            finish.SetResult(result);
        }
        else
        {
            finish.SetResult(result);
            await Assert.That(await other).IsSameReferenceAs(result);
        }
        await Assert.That(await Call(ct)).IsSameReferenceAs(result);
        await Assert.That(starts).IsEqualTo(1);

        Task<ToolExecutionResult> Call(CancellationToken token) => waits.RunAsync(new("project", BridgeCommandTypes.RunTestsEditMode),
            work => { starts++; return finish.Task.WaitAsync(work); }, () => "Running tests", token, cancelWork: true);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ResumedRestartOnlyRelaunchesItsOwnStalledEditor(bool own, CancellationToken ct)
    {
        var clock = new Clock();
        var waits = new ClientOperationWaits(TimeSpan.FromSeconds(6), clock, ct);
        var finish = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int launches = 0;
        var first = Call();
        clock.Advance(TimeSpan.FromSeconds(3));
        await Assert.That((await first).ReturnValue!).Contains("continue waiting");
        var retry = Call();
        finish.SetResult(own ? ToolExecutionResult.Timeout(TimeSpan.FromMinutes(3))
                             : ToolExecutionResult.NotConnected("project", "another restart is stuck"));
        await Assert.That((await retry).Outcome).IsEqualTo(own ? ToolOutcome.Success : ToolOutcome.NotConnected);
        await Assert.That(launches).IsEqualTo(own ? 2 : 1);

        Task<ToolExecutionResult> Call() => waits.RunAsync(new("project", "restart"),
            _ => Interlocked.Increment(ref launches) == 1 ? finish.Task : Task.FromResult(ToolExecutionResult.Success("")),
            () => "Restarting", ct, retry: result => result.Outcome == ToolOutcome.Timeout);
    }

    [Test]
    [Arguments(BridgeCommandTypes.RunTestsEditMode)]
    [Arguments(BridgeCommandTypes.ReimportAssets)]
    public async Task ExplicitCancellationStopsWaitingForTheAttachedOperation(string tool, CancellationToken ct)
    {
        using var caller = new CancellationTokenSource();
        var began = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = new ClientOperationWaits(TimeSpan.FromMinutes(10), new Clock(), ct);
        var pending = waits.RunAsync(new("project", tool), async token =>
        {
            began.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return ToolExecutionResult.Success("");
        }, () => "", caller.Token, cancelWork: true);
        var workToken = await began.Task.WaitAsync(ct);
        caller.Cancel();
        await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        await Assert.That(workToken.IsCancellationRequested).IsTrue();
    }

    [Test]
    [Arguments(BridgeCommandTypes.RunTestsEditMode)]
    [Arguments(BridgeCommandTypes.RefreshAssetDatabase)]
    public async Task CancellingOneWaiterLetsAnotherCollectTheResult(string tool, CancellationToken ct)
    {
        var waits = new ClientOperationWaits(TimeSpan.FromMinutes(10), new Clock(), ct);
        using var caller = new CancellationTokenSource();
        var finish = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken work = default;
        int starts = 0;
        var first = Call(caller.Token);
        var second = Call(ct);
        caller.Cancel();
        await Assert.That(async () => await first).Throws<OperationCanceledException>();
        await Assert.That(work.IsCancellationRequested).IsFalse();
        var result = ToolExecutionResult.Success("", "finished");
        finish.SetResult(result);
        await Assert.That(await second).IsSameReferenceAs(result);
        await Assert.That(starts).IsEqualTo(1);

        Task<ToolExecutionResult> Call(CancellationToken callerToken) => waits.RunAsync(new("project", tool),
            token => { starts++; work = token; return finish.Task.WaitAsync(token); }, () => "Working", callerToken, cancelWork: true);
    }
}
