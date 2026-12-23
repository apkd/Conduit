#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Conduit;
using NUnit.Framework;
using UnityEditor.SceneManagement;

public sealed class EditorCommandSchedulerTests
{
    [Test]
    public void AcknowledgementStartsWorkWithoutAPlayerLoopTick()
    {
        var acknowledgement = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new Editor(acknowledgement.Task);
        editor.Command("snippet");
        editor.Runner.Pump();
        Assert.That(editor.Starts, Is.Empty);

        acknowledgement.SetResult(true);
        try
        {
            // simulate Edit Mode updates while Unity's synchronization context is not being drained
            Assert.That(SpinWait.SpinUntil(() =>
            {
                editor.Runner.Pump();
                return editor.Starts.Count > 0;
            }, TimeSpan.FromSeconds(2)), Is.True);
        }
        finally
        {
            editor.FinishAll();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RestartChecksTheClientAndScenesAfterAcknowledgement(bool disconnect)
    {
        var acknowledgement = new TaskCompletionSource<bool>();
        var editor = new Editor(acknowledgement.Task);
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        try
        {
            editor.Command("restart", BridgeCommandTypes.Restart);
            editor.Runner.Pump();
            Assert.That(editor.Results, Is.Empty);

            Assert.That(EditorSceneManager.MarkSceneDirty(scene), Is.True);
            if (disconnect)
                editor.Disconnect(1);
            acknowledgement.SetResult(true);
            Assert.That(SpinWait.SpinUntil(() =>
            {
                editor.Runner.Pump();
                return editor.Results.ContainsKey("restart");
            }, TimeSpan.FromSeconds(2)), Is.True);
            Assert.That(editor.Results["restart"].Result.outcome,
                Is.EqualTo(disconnect ? ToolOutcome.Cancelled : ToolOutcome.DirtyScene));
            Assert.That(scene.isDirty, Is.True);
        }
        finally { EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void QueuedDiscardReleasesItsPlaceWhenCancelledOrDisconnected(bool disconnect)
    {
        var editor = new Editor();
        var discard = Discard();
        editor.Command("running");
        editor.Receive(discard, 2);
        editor.Command("next");
        editor.Runner.Pump();
        try
        {
            Assert.That(editor.Starts, Is.EqualTo(new[] { "running" }));
            editor.Receive(discard, 3);
            editor.Runner.Pump();
            Assert.That(editor.Results["discard"].Result.outcome, Is.EqualTo(ToolOutcome.Exception));
            if (disconnect)
                editor.Disconnect(2);
            else
                editor.Receive(BridgeMessage.CreateCancelCommand("discard"), 2);
            editor.Runner.Pump();

            Assert.That(editor.Starts, Is.EqualTo(new[] { "running", "next" }));
            editor.Receive(discard, 3);
            editor.Runner.Pump();
            Assert.That(editor.Results["discard"].Client, Is.EqualTo(3));
            Assert.That(editor.Results["discard"].Result.outcome, Is.EqualTo(ToolOutcome.Cancelled));
        }
        finally { editor.FinishAll(); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DiscardReceivedAfterDisconnectCannotBeRevivedOnRetry(bool retryBeforeFailedAcknowledgement)
    {
        var editor = new Editor();
        var discard = Discard();
        editor.Disconnect(1);
        editor.Receive(discard);
        if (!retryBeforeFailedAcknowledgement)
            editor.Runner.Pump();
        editor.Receive(discard, 2);
        editor.Runner.Pump();
        Assert.That(editor.Results["discard"].Result.outcome, Is.EqualTo(ToolOutcome.Cancelled));
    }

    static BridgeMessage Discard() => BridgeMessage.CreateCommand("discard", new()
    {
        command_type = BridgeCommandTypes.DiscardScenes,
        target = $"Assets/{Guid.NewGuid():N}.unity",
    });

    [TestCase(false)]
    [TestCase(true)]
    public void RepeatingAModeCommandReturnsItsOriginalResult(bool delivered)
    {
        var editor = new Editor { Deliver = delivered };
        var previous = OperationPersistence.RestoreActiveOperation();
        try
        {
            var mode = BridgeMessage.CreateCommand("mode", new() { command_type = BridgeCommandTypes.EditMode });
            editor.Receive(mode);
            if (!delivered)
                editor.Command("intervening", BridgeCommandTypes.EditMode);
            editor.Runner.Pump();
            var original = editor.Results["mode"].Result;
            Assert.That(original.outcome, Is.EqualTo(ToolOutcome.Success));
            editor.Runner.Pump(); // process any pending delivery confirmations

            editor.Deliver = true;
            editor.Receive(mode, 2);
            editor.Runner.Pump();
            Assert.That(editor.Results["mode"].Result, Is.SameAs(original));
            Assert.That(editor.Results["mode"].Client, Is.EqualTo(2));
        }
        finally
        {
            if (previous != null)
                OperationPersistence.SaveActiveOperation(previous, previous.Kind);
        }
    }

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
    public void RepeatedCommandDoesNotStartAgainIfItsResultIsGone()
    {
        var editor = new Editor();
        editor.Receive(BridgeMessage.CreateCommand("forgotten", new() { command_type = BridgeCommandTypes.ExecuteCode, attach_only = true }));
        editor.Runner.Pump();
        Assert.That(editor.Results["forgotten"].Result.diagnostic, Is.EqualTo(BridgeContract.UnknownRequestDiagnostic));
        Assert.That(editor.Starts, Is.Empty);
    }

    [Test]
    public async Task ReconnectToQueuedImportReceivesItsResultAndLegacyRetryDoesNotRunItAgain()
    {
        var editor = new Editor();
        var previous = OperationPersistence.RestoreActiveOperation();
        var import = BridgeMessage.CreateCommand("import", new()
        {
            command_type = BridgeCommandTypes.ReimportAssets, target = Guid.NewGuid().ToString("N"), // matches nothing
        });
        editor.Command("running");
        editor.Receive(import);
        editor.Runner.Pump();
        try
        {
            editor.Disconnect(1);
            editor.Receive(BridgeMessage.CreateResumeCommand("import"), 2);
            editor.Runner.Pump();
            Assert.That(editor.Results.ContainsKey("import"), Is.False);
            editor.Finish("running");
            await Task.Yield();
            editor.Runner.Pump();

            var (client, result) = editor.Results["import"];
            Assert.That(client, Is.EqualTo(2));
            Assert.That(result.outcome, Is.EqualTo(ToolOutcome.Exception));
            editor.Runner.Pump(); // process the successful result write
            editor.Receive(import, 3);
            editor.Runner.Pump();
            Assert.That(editor.Results["import"].Result, Is.SameAs(result));
            Assert.That(editor.Results["import"].Client, Is.EqualTo(3));
            editor.Receive(BridgeMessage.CreateResumeCommand("import"), 4);
            editor.Runner.Pump();
            Assert.That(editor.Results["import"].Result, Is.SameAs(result));
            Assert.That(editor.Results["import"].Client, Is.EqualTo(4));
        }
        finally
        {
            editor.FinishAll();
            if (previous != null)
                OperationPersistence.SaveActiveOperation(previous, previous.Kind);
        }
    }

    [Test]
    public async Task RestoredReimportReportsItsPersistedPathsInsteadOfRunningTheQueryAgain()
    {
        var editor = new Editor();
        var previous = OperationPersistence.RestoreActiveOperation();
        const string filename = "JsonOverwriteMaterial.mat";
        try
        {
            OperationPersistence.SaveActiveOperation(new()
            {
                RequestID = "restored", CommandType = BridgeCommandTypes.ReimportAssets, Target = Guid.NewGuid().ToString("N"),
                ReimportAssetPaths = new[] { "Packages/dev.tryfinally.conduit/Tests/EditMode/TestAssets/" + filename },
            }, BridgeCommandKind.ReimportAssets);
            editor.Runner.EnqueueConnected();
            editor.Receive(BridgeMessage.CreateResumeCommand("restored"), 2);
            editor.Runner.Pump();
            for (var update = 0; update < 1000 && !editor.Results.ContainsKey("restored"); update++)
                await Task.Yield();

            var (client, result) = editor.Results["restored"];
            Assert.That(client, Is.EqualTo(2));
            Assert.That(result.outcome, Is.EqualTo(ToolOutcome.Success));
            Assert.That(result.return_value, Does.Contain(filename));
        }
        finally
        {
            if (previous != null)
                OperationPersistence.SaveActiveOperation(previous, previous.Kind);
            else
                OperationPersistence.ClearActiveOperation();
        }
    }

    [Test]
    public void ResumeAfterReloadFindsOnlyUnexpiredImportResults()
    {
        var editor = new Editor();
        var previous = OperationPersistence.TakePendingResults();
        try
        {
            var cache = new EditorResultCache();
            var expired = new PersistedPendingResultState { CommandType = BridgeCommandTypes.ReimportAssets, RequestID = "expired" };
            var finished = new PersistedPendingResultState { CommandType = BridgeCommandTypes.RefreshAssetDatabase, RequestID = "finished",
                Result = new() { outcome = ToolOutcome.CompileError } };
            cache.Add(expired);
            cache.MarkDelivered(expired);
            cache.Add(finished);
            cache.MarkDelivered(finished);
            expired.ExpiresUtcTicks = DateTime.UtcNow.AddSeconds(-1).Ticks;
            cache.Add(new() { CommandType = BridgeCommandTypes.Show, RequestID = "unrelated" });
            OperationPersistence.SavePendingResults(cache);
            editor.Runner.RestorePendingResults();

            editor.Receive(BridgeMessage.CreateResumeCommand("finished"));
            editor.Receive(BridgeMessage.CreateResumeCommand("expired"));
            editor.Receive(BridgeMessage.CreateResumeCommand("unrelated"));
            editor.Runner.Pump();
            Assert.That(editor.Results["finished"].Result.outcome, Is.EqualTo(ToolOutcome.CompileError));
            Assert.That(editor.Results["expired"].Result.outcome, Is.EqualTo(ToolOutcome.Exception));
            Assert.That(editor.Results["unrelated"].Result.outcome, Is.EqualTo(ToolOutcome.Exception));
            Assert.That(editor.Runner.ActiveCommandType, Is.Null);
        }
        finally { OperationPersistence.SavePendingResults(previous); }
    }

    [Test]
    public void DeliveredDiscardCanReportItsOutcomeEvenWithOversizedLogs()
    {
        var cache = new EditorResultCache();
        var entry = new PersistedPendingResultState
        {
            RequestID = "discard",
            CommandType = BridgeCommandTypes.DiscardScenes,
            Result = new() { logs = new string('x', 4 * 1024 * 1024) },
        };
        cache.Add(entry);
        cache.MarkDelivered(entry);
        Assert.That(cache.Find("discard")?.Result.outcome, Is.EqualTo(ToolOutcome.Success));
    }

    [Test]
    public void DisplacedTestResultStillAnswersItsRequestId()
    {
        // a reconnecting client repeats the original run command; finding its outcome prevents a second run.
        var cache = new EditorResultCache();
        cache.Add(new() { RequestID = "run", CommandType = BridgeCommandTypes.RunTestsEditMode, Result = new() { outcome = ToolOutcome.TestFailed } });
        cache.Add(new() { RequestID = "show", CommandType = BridgeCommandTypes.Show });
        Assert.That(cache.Find("run")?.Result.outcome, Is.EqualTo(ToolOutcome.TestFailed));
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

    [Test]
    public async Task CommandsOfAClientThatStaysAwayAreDropped()
    {
        var editor = new Editor();
        editor.Command("running");
        editor.Command("gone", BridgeCommandTypes.Show);
        editor.Command("reattached", BridgeCommandTypes.ReimportAssets);
        editor.Runner.Pump();
        try
        {
            editor.Disconnect(1);
            editor.Runner.Pump();
            Assert.That(editor.Tokens["running"].IsCancellationRequested, Is.False);

            editor.Receive(BridgeMessage.CreateResumeCommand("reattached"), 2);
            editor.Now += 3600;
            editor.Runner.Pump();
            Assert.That(await Task.Run(() => editor.Tokens["running"].WaitHandle.WaitOne(TimeSpan.FromSeconds(5))), Is.True);
            Assert.That(editor.Runner.HasOutstandingClientWork(2), Is.True);

            editor.Receive(BridgeMessage.CreateResumeCommand("gone"), 3);
            editor.Runner.Pump();
            Assert.That(editor.Results["gone"].Result.diagnostic, Is.EqualTo(BridgeContract.UnknownRequestDiagnostic));
        }
        finally { editor.FinishAll(); }
    }

    [Test]
    public void SnippetThatIgnoresCancellationStopsBlockingExclusiveCommands()
    {
        var editor = new Editor();
        editor.Command("stubborn");
        editor.Command("exclusive", BridgeCommandTypes.Show);
        editor.Runner.Pump();
        try
        {
            editor.Receive(BridgeMessage.CreateCancelCommand("stubborn"));
            editor.Now++;
            editor.Runner.Pump();
            Assert.That(editor.Results.ContainsKey("exclusive"), Is.False);

            editor.Now += 3600;
            editor.Runner.Pump();
            var detached = editor.Results["stubborn"].Result;
            Assert.That(detached.outcome, Is.EqualTo(ToolOutcome.Cancelled));
            Assert.That(editor.Results.ContainsKey("exclusive"), Is.True);

            // its late completion has no request left to answer
            editor.Finish("stubborn");
            editor.Runner.Pump();
            Assert.That(editor.Results["stubborn"].Result, Is.SameAs(detached));
        }
        finally { editor.FinishAll(); }
    }

    [Test]
    public void ReloadTellsQueuedCommandsThatTheyNeverStarted()
    {
        var originalState = OperationPersistence.TakePendingResults();
        var editor = new Editor(new TaskCompletionSource<bool>().Task);
        try
        {
            editor.Command("snippet");
            editor.Runner.Pump();
            editor.Command("import", BridgeCommandTypes.RefreshAssetDatabase); // arrives in the update that reloads
            editor.Command("tests", BridgeCommandTypes.RunTestsEditMode);
            editor.Runner.PrepareForAssemblyReload();

            var reloaded = new Editor();
            reloaded.Runner.RestorePendingResults();
            reloaded.Receive(BridgeMessage.CreateResumeCommand("snippet"));
            reloaded.Receive(BridgeMessage.CreateResumeCommand("import"));
            reloaded.Command("tests", BridgeCommandTypes.RunTestsEditMode);
            reloaded.Runner.Pump();
            foreach (var id in new[] { "snippet", "import", "tests" })
                Assert.That(reloaded.Results[id].Result.diagnostic, Is.EqualTo(BridgeContract.NotStartedDiagnostic));
        }
        finally { OperationPersistence.SavePendingResults(originalState); }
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
        internal double Now = 1;

        internal Editor(Task<bool>? acknowledgement = null) => Runner = new(
            (client, _, _) => acknowledgement ?? Task.FromResult(!disconnected.Contains(client)),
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
            }, id => !disconnected.Contains(id), () => Now);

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
