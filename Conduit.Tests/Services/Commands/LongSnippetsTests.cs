using Clock = Microsoft.Extensions.Time.Testing.FakeTimeProvider;

namespace Conduit;

public sealed class LongSnippetsTests
{
    static readonly TimeSpan replyAfter = TimeSpan.FromSeconds(55);
    readonly Clock clock = new();
    readonly TaskCompletionSource<ToolExecutionResult> work = new();
    readonly LongSnippets snippets;
    CancellationToken workToken;

    public LongSnippetsTests() => snippets = new(replyAfter, clock);

    Task<ToolExecutionResult> Run(string? name = "12.cs", CancellationToken caller = default) => snippets.RunAsync("project", () => name, token =>
    {
        workToken = token;
        return work.Task;
    }, caller);

    Task<ToolExecutionResult> FollowUp(string snippet) => snippets.TryFollowUp("project", snippet, CancellationToken.None)!;

    [Test]
    public async Task LongSnippetContinuesAndItsResultCanBeCollectedOnce()
    {
        using var caller = new CancellationTokenSource();
        var reply = Run(caller: caller.Token);
        clock.Advance(replyAfter);
        await Assert.That((await reply).Diagnostic).Contains("Collect(\"12.cs\");");
        await caller.CancelAsync();
        await Assert.That(workToken.IsCancellationRequested).IsFalse();

        var second = FollowUp("Collect(\"12.cs\");");
        clock.Advance(replyAfter);
        await Assert.That((await second).Diagnostic).Contains("Collect(\"12.cs\");");

        work.SetResult(new() { Outcome = ToolOutcome.Success, ReturnValue = "42" });
        await Assert.That((await FollowUp("return await Collect(\"12.cs\")")).ReturnValue).IsEqualTo("42");
        await Assert.That((await FollowUp("Collect(\"12.cs\");")).Outcome).IsEqualTo(ToolOutcome.Exception);
    }

    [Test]
    public async Task LongSnippetCanBeStopped()
    {
        var reply = Run();
        clock.Advance(replyAfter);
        await reply;

        var stopped = FollowUp("Cancel(\"12.cs\");");
        await Assert.That(workToken.IsCancellationRequested).IsTrue();
        work.SetResult(new() { Outcome = ToolOutcome.Cancelled });
        await Assert.That((await stopped).Outcome).IsEqualTo(ToolOutcome.Cancelled);
    }

    [Test]
    public async Task CallerStillCancelsASnippetThatItWaitsFor()
    {
        using var caller = new CancellationTokenSource();
        var reply = Run(caller: caller.Token);
        await caller.CancelAsync();
        await Assert.That(workToken.IsCancellationRequested).IsTrue();
        work.SetResult(new() { Outcome = ToolOutcome.Cancelled });
        await Assert.That((await reply).Outcome).IsEqualTo(ToolOutcome.Cancelled);
    }

    [Test]
    public async Task RunsOfTheSameSnippetHaveSeparateResults()
    {
        var first = Run();
        var other = new TaskCompletionSource<ToolExecutionResult>();
        var second = snippets.RunAsync("project", () => "12.cs", _ => other.Task, CancellationToken.None);
        clock.Advance(replyAfter);
        await first;
        var followUp = (await second).Diagnostic!.Split('\n').Single(line => line.Contains("Collect")).Split("snippet: ")[1];

        other.SetResult(new() { Outcome = ToolOutcome.Success, ReturnValue = "second" });
        work.SetResult(new() { Outcome = ToolOutcome.Success, ReturnValue = "first" });
        await Assert.That((await FollowUp(followUp)).ReturnValue).IsEqualTo("second");
        await Assert.That((await FollowUp("Collect(\"12.cs\");")).ReturnValue).IsEqualTo("first");
    }

    [Test]
    public async Task OnlyOneOfTwoCollectorsGetsTheResult()
    {
        var reply = Run();
        clock.Advance(replyAfter);
        await reply;

        var collectors = new[] { FollowUp("Collect(\"12.cs\");"), FollowUp("Collect(\"12.cs\");") };
        work.SetResult(new() { Outcome = ToolOutcome.Success, ReturnValue = "42" });
        var results = await Task.WhenAll(collectors);
        await Assert.That(results.Count(result => result.ReturnValue == "42")).IsEqualTo(1);
    }

    [Test]
    public async Task SnippetThatNeverStartedIsCancelled()
    {
        var reply = Run(name: null);
        clock.Advance(replyAfter);
        await Assert.That((await reply).Outcome).IsEqualTo(ToolOutcome.Timeout);
        await Assert.That(workToken.IsCancellationRequested).IsTrue();
    }

    [Test]
    [Arguments("Collect(\"12.cs\"); return 1;")]
    [Arguments("var result = Collect(\"12.cs\");")]
    [Arguments("return 1;")]
    public async Task OtherSnippetsAreNotFollowUps(string snippet)
        => await Assert.That(snippets.TryFollowUp("project", snippet, CancellationToken.None) is null).IsTrue();
}
