namespace Conduit;

public sealed class UnityDialogsTests
{
    static readonly TimeSpan interval = TimeSpan.FromMilliseconds(1);

    [Test]
    public async Task DialogsAreClosedUntilTheWorkEnds()
    {
        var work = new TaskCompletionSource();
        var open = new Queue<string>(["Save?", "Delete?", "Save?"]);
        var dialogs = new UnityDialogs(
            () => open.TryPeek(out var title) ? [new(title, false, "test", true, open.Count)] : [],
            _ =>
            {
                open.Dequeue();
                if (open.Count == 0)
                    work.SetResult();
            },
            _ => throw new InvalidOperationException("Only script updates are accepted.")
        );

        await Assert.That(await dialogs.AnswerWhileAsync(work.Task, interval)).IsTrue();
        await Assert.That(dialogs.Report).Contains("\"Save?\" dialog 2 times").And.Contains("\"Delete?\" dialog.");
    }

    [Test]
    public async Task TermsWindowCannotBeAnsweredThroughAnotherTitle()
    {
        var terms = UnityWindowTitleClassifier.TermsTitle;
        var dialogs = UnityDialogs.AnswerableDialogs([
            new(terms + " <2>", true, "x11", true, 1),
            new(terms, true, "x11", true, 1),
        ]);
        await Assert.That(dialogs).IsEmpty();
    }

    [Test]
    public async Task ScriptUpdatesAreAccepted()
    {
        var accepted = new TaskCompletionSource();
        var dialogs = new UnityDialogs(
            () => accepted.Task.IsCompleted ? [] : [new(UnityDialogs.ScriptUpdateTitle, false, "test", true, 1)],
            _ => throw new InvalidOperationException("Closing the dialog declines the update."),
            _ => accepted.SetResult()
        );

        await Assert.That(await dialogs.AnswerWhileAsync(accepted.Task, interval)).IsTrue();
        await Assert.That(dialogs.Report).Contains("\"Yes\"");
    }

    [Test]
    public async Task DialogThatStaysOpenEndsTheWait()
    {
        var closing = 0;
        var dialogs = new UnityDialogs(() => [new("Fatal", false, "test", true, 1)], _ => closing++, _ => { });
        await Assert.That(await dialogs.AnswerWhileAsync(new TaskCompletionSource().Task, interval)).IsFalse();
        await Assert.That(closing).IsGreaterThan(1);
        await Assert.That(dialogs.Report).Contains("does not close");
    }
}
