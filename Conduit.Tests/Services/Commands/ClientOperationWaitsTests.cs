using Clock = Microsoft.Extensions.Time.Testing.FakeTimeProvider;

namespace Conduit;

[Timeout(15_000)]
public sealed class ClientOperationWaitsTests
{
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
    public async Task AnUncollectedResultDoesNotReplaceALaterRun(CancellationToken ct)
    {
        var clock = new Clock();
        var waits = new ClientOperationWaits(TimeSpan.FromSeconds(4), clock, ct);
        var finish = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = waits.RunAsync(new("project", "reimport_assets", "Icon"), _ => finish.Task, () => "Importing", ct);
        clock.Advance(TimeSpan.FromSeconds(3));
        await Assert.That((await first).ReturnValue!).Contains("continue waiting");
        finish.SetResult(ToolExecutionResult.Success("", "old"));
        clock.Advance(TimeSpan.FromMinutes(3));
        var fresh = await waits.RunAsync(new("project", "reimport_assets", "Icon"),
            _ => Task.FromResult(ToolExecutionResult.Success("", "new")), () => "Importing", ct);
        await Assert.That(fresh.ReturnValue).IsEqualTo("new");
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
    public async Task ExplicitCancellationStillStopsAnAttachedTest(CancellationToken ct)
    {
        using var caller = new CancellationTokenSource();
        var began = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = new ClientOperationWaits(TimeSpan.FromMinutes(10), new Clock(), ct);
        var pending = waits.RunAsync(new("project", "run_tests_editmode"), async token =>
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
}
