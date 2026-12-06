#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Conduit;
using NUnit.Framework;

public sealed class EditorCommandSchedulerTests
{
    [Test]
    public async Task OutOfOrderCompletionAndCancellationRespectTheExclusiveBarrier()
    {
        var editor = new Editor();
        editor.Command("first");
        editor.Command("references", BridgeCommandTypes.CompilationReferences);
        editor.Command("second");
        editor.Command("blobs", BridgeCommandTypes.AssemblyBlob);
        editor.Command("barrier", BridgeCommandTypes.Show);
        editor.Command("reflect", BridgeCommandTypes.Reflect);
        editor.Command("il", BridgeCommandTypes.ViewIl);
        editor.Command("queued");
        editor.Runner.Pump();
        try
        {
            Assert.That(editor.Starts, Is.EqualTo(new[] { "first", "second" }));
            editor.Command("status", BridgeCommandTypes.Status);
            editor.Runner.Pump();
            Assert.That(editor.Results.Keys, Is.EquivalentTo(new[] { "references", "blobs", "status" }));

            editor.Receive(BridgeMessage.CreateCancelCommand("queued"));
            editor.Receive(BridgeMessage.CreateCancelCommand("first"));
            editor.Runner.Pump();
            Assert.That(editor.Results["queued"].Result.outcome, Is.EqualTo(ToolOutcome.Cancelled));
            Assert.That(await Task.Run(() => editor.Tokens["first"].WaitHandle.WaitOne(TimeSpan.FromSeconds(5))), Is.True);

            editor.Finish("second");
            await Task.Yield();
            editor.Runner.Pump();
            Assert.That(editor.Results["second"].Result.return_value, Is.EqualTo("second"));
            Assert.That(editor.Results.ContainsKey("barrier"), Is.False);
            Assert.That(editor.Results.ContainsKey("reflect"), Is.False);
            Assert.That(editor.Results.ContainsKey("il"), Is.False);
            Assert.That(editor.Tokens["second"].IsCancellationRequested, Is.False);

            editor.Finish("first");
            await Task.Yield();
            editor.Runner.Pump();
            Assert.That(editor.Results.ContainsKey("barrier"), Is.True);
            Assert.That(editor.Results.ContainsKey("reflect"), Is.True);
            Assert.That(editor.Results.ContainsKey("il"), Is.True);
            Assert.That(editor.Starts, Does.Not.Contain("queued"));
        }
        finally { editor.FinishAll(); }
    }

    [Test]
    public async Task ResumeReattachesAndReplaysOnlyTheRequestedId()
    {
        var editor = new Editor();
        editor.Command("running");
        editor.Command("sibling");
        editor.Runner.Pump();
        try
        {
            editor.Receive(BridgeMessage.CreateResumeCommand("running"), 2);
            editor.Receive(BridgeMessage.CreateCommand("running", new() { command_type = BridgeCommandTypes.ExecuteCode }), 2);
            editor.Receive(BridgeMessage.CreateCancelCommand("running"), 2);
            editor.Runner.Pump();
            Assert.That(editor.Results["running"].Result.outcome, Is.EqualTo(ToolOutcome.Exception));
            Assert.That(editor.Tokens["running"].IsCancellationRequested, Is.False);

            editor.Disconnect(1);
            editor.Receive(BridgeMessage.CreateResumeCommand("running"), 2);
            editor.Receive(BridgeMessage.CreateCancelCommand("running"), 1);
            editor.Runner.Pump();
            editor.Finish("running");
            await Task.Yield();
            editor.Runner.Pump();
            Assert.That(editor.Results["running"].Client, Is.EqualTo(2));
            Assert.That(editor.Results["running"].Result.return_value, Is.EqualTo("running"));

            editor.Receive(BridgeMessage.CreateResumeCommand("running"), 3);
            editor.Receive(BridgeMessage.CreateResumeCommand("unknown"), 3);
            editor.Runner.Pump();
            Assert.That(editor.Results["running"].Client, Is.EqualTo(3));
            Assert.That(editor.Results["unknown"].Result.outcome, Is.EqualTo(ToolOutcome.Exception));
            Assert.That(editor.Starts, Is.EqualTo(new[] { "running", "sibling" }));
        }
        finally { editor.FinishAll(); }
    }

    [Test]
    public void UndeliveredExclusiveResultSurvivesLargePayloadsAndInterleavedReads()
    {
        var editor = new Editor { Deliver = false };
        editor.Command("exclusive", BridgeCommandTypes.Show);
        editor.Runner.Pump();
        var original = editor.Results["exclusive"].Result;
        editor.Command("metadata", BridgeCommandTypes.AssemblyBlob);
        editor.Command("exclusive", BridgeCommandTypes.Show);
        editor.Runner.Pump();
        Assert.That(editor.Results["exclusive"].Result, Is.SameAs(original));

        var cache = new EditorResultCache();
        var large = new PersistedPendingResultState
        {
            RequestID = "large",
            CommandType = BridgeCommandTypes.Show,
            Result = BridgeCommandResult.Success(new string('x', 4 * 1024 * 1024)),
        };
        cache.Add(large);
        for (var index = 0; index < 64; index++)
            cache.Add(new() { RequestID = index.ToString(), CommandType = BridgeCommandTypes.ExecuteCode });
        Assert.That(cache.Find("large"), Is.SameAs(large));
        cache.MarkDelivered(large);
        Assert.That(cache.Find("large"), Is.Null);
    }

    [Test]
    public async Task ReloadReplaysEachInterruptedOrCompletedRequestWithoutInvocation()
    {
        var originalState = OperationPersistence.TakePendingResults();
        var editor = new Editor();
        try
        {
            editor.Command("interrupted-a");
            editor.Command("completed");
            editor.Command("interrupted-b");
            editor.Runner.Pump();
            editor.Finish("completed");
            await Task.Yield();
            editor.Runner.PrepareForAssemblyReload();

            var reloaded = new Editor();
            reloaded.Runner.RestorePendingResults();
            foreach (var id in editor.Starts.AsEnumerable().Reverse())
                reloaded.Receive(BridgeMessage.CreateResumeCommand(id));
            reloaded.Runner.Pump();

            Assert.That(reloaded.Results["completed"].Result.return_value, Is.EqualTo("completed"));
            foreach (var id in new[] { "interrupted-a", "interrupted-b" })
                Assert.That(reloaded.Results[id].Result.diagnostic, Does.Contain("domain reload"));
            Assert.That(reloaded.Starts, Is.Empty);
        }
        finally
        {
            editor.FinishAll();
            OperationPersistence.SavePendingResults(originalState);
        }
    }

    sealed class Editor
    {
        internal readonly List<string> Starts = new();
        internal readonly Dictionary<string, CancellationToken> Tokens = new();
        internal readonly Dictionary<string, (int Client, BridgeCommandResult Result)> Results = new();
        readonly Dictionary<string, TaskCompletionSource<BridgeCommandResult>> pending = new();
        readonly HashSet<int> disconnected = new();
        internal readonly CommandScheduler Runner;
        internal bool Deliver = true;

        internal Editor() => Runner = new(
            (_, _, _) => Task.FromResult(true),
            (client, id, result, _) =>
            {
                Results[id] = (client, result);
                return Task.FromResult(Deliver);
            },
            (operation, ct) =>
            {
                var id = operation.RequestID;
                Starts.Add(id);
                Tokens.Add(id, ct);
                return (pending[id] = new()).Task;
            }, id => !disconnected.Contains(id));

        internal void Receive(BridgeMessage message, int client = 1)
        {
            if (Runner.AcceptIncomingSnippet(client, message))
                Runner.EnqueueIncomingCommand(client, message);
        }

        internal void Disconnect(int client)
        {
            disconnected.Add(client);
            Runner.EnqueueClientDisconnected(client);
        }

        internal void Command(string id, string kind = BridgeCommandTypes.ExecuteCode)
            => Receive(BridgeMessage.CreateCommand(id, new() { command_type = kind, track_usage = false }));

        internal void Finish(string id) => pending[id].TrySetResult(BridgeCommandResult.Success(id));

        internal void FinishAll()
        {
            foreach (var id in pending.Keys)
                Finish(id);
        }
    }
}
