#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Conduit;
using Conduit.Runtime;
using NUnit.Framework;

public sealed class RuntimeTransportTests
{
    [Test]
    public async Task DisposeStopsSynchronousReaderBeforeReturning()
    {
        using var input = new BlockingReadStream();
        using var output = new MemoryStream();
        using var connection = new RuntimeDuplexConnection(input, output, static () => true, readSynchronously: true);
        var read = connection.Reader.ReadLineAsync();
        await CompletesAsync(input.Entered.Task);

        connection.Dispose();

        Assert.That(input.Exited, Is.True);
        Assert.That(connection.IsConnected, Is.False);
        Assert.That(output.CanWrite, Is.False);
        await CompletesAsync(read);
        Assert.ThrowsAsync<ObjectDisposedException>(async () => await read);
        connection.Dispose();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task EndpointShutdownClosesClientsDuringHandshakeAndAfterHello(bool handshakeComplete)
    {
        using var endpoint = new RuntimeBridgeEndpoint();
        using var shutdown = new CancellationTokenSource();
        var hello = BridgeMessage.CreateHello(new BridgeProjectHandshake
        {
            session_instance_id = endpoint.SessionInstanceId,
        });
        using var input = new BlockingReadStream(handshakeComplete ? BridgeProtocol.Serialize(hello) + "\n" : "");
        using var output = new SignaledWriteStream();
        using var connection = new RuntimeDuplexConnection(input, output, static () => true, readSynchronously: true);
        var client = (Task)typeof(RuntimeBridgeEndpoint)
            .GetMethod("RunClientAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(endpoint, new object[] { connection, shutdown.Token })!;
        await CompletesAsync(input.Entered.Task);
        if (handshakeComplete)
            await CompletesAsync(output.Written.Task);

        shutdown.Cancel();

        Assert.That(input.Exited, Is.True);
        Assert.That(connection.IsConnected, Is.False);
        await CompletesAsync(client);
        await client;
    }

    [Test]
    public async Task ClosingConnectionPreservesPendingWriteFailure()
    {
        using var input = new MemoryStream();
        using var output = new BlockingWriteStream();
        using var connection = new RuntimeDuplexConnection(input, output, static () => true);
        var write = connection.WriteAsync("pending", CancellationToken.None);

        connection.Dispose();

        await CompletesAsync(write);
        Assert.ThrowsAsync<IOException>(async () => await write);
    }

    [Test]
    public async Task PlayerRequestsShareSnippetTimeButNotCancellationOrResults()
    {
        var started = new List<string>();
        var first = new TaskCompletionSource<BridgeCommandResult>();
        var second = new TaskCompletionSource<BridgeCommandResult>();
        var tokens = new Dictionary<string, CancellationToken>();
        var dispatcher = new RuntimeBridgeDispatcher(Execute);
        using var outputA = new DelayedFirstWriteStream();
        using var outputB = new MemoryStream();
        using var connectionA = new RuntimeDuplexConnection(new MemoryStream(), outputA, static () => true);
        using var connectionB = new RuntimeDuplexConnection(new MemoryStream(), outputB, static () => true);
        using var sessionA = new RuntimeBridgeSession(1, connectionA, dispatcher, "", CancellationToken.None);
        using var sessionB = new RuntimeBridgeSession(2, connectionB, dispatcher, "", CancellationToken.None);
        var admission = Submit(sessionA, "same-id", BridgeCommandTypes.ExecuteCode, "first");
        await Submit(sessionB, "same-id", BridgeCommandTypes.ExecuteCode, "second");
        dispatcher.Pump();
        Assert.That(started, Is.Empty, "A later ACK cannot reorder admitted calls.");
        outputA.Release.TrySetResult(true);
        await admission;
        await Submit(sessionA, "refs", BridgeCommandTypes.CompilationReferences, "references");
        await Submit(sessionA, "barrier", BridgeCommandTypes.Show, "barrier");
        await Submit(sessionA, "reflect", BridgeCommandTypes.Reflect, "reflect");
        await Submit(sessionB, "il", BridgeCommandTypes.ViewIl, "il");
        await Submit(sessionA, "cancelled", BridgeCommandTypes.ExecuteCode, "queued");
        await Submit(sessionB, "after", BridgeCommandTypes.ExecuteCode, "after");
        dispatcher.Pump();
        Assert.That(started, Is.EqualTo(new[] { "first", "second", "references" }));

        sessionA.Cancel("same-id");
        sessionA.Cancel("cancelled");
        await Submit(sessionA, "probe", BridgeCommandTypes.Status, "status");
        dispatcher.Pump();
        Assert.That(started.Last(), Is.EqualTo("status"));
        Assert.That(tokens["first"].WaitHandle.WaitOne(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(tokens["second"].IsCancellationRequested, Is.False);
        Assert.That(Results(outputA)["cancelled"].outcome, Is.EqualTo(ToolOutcome.Cancelled));
        Assert.That(Results(outputA).ContainsKey("same-id"), Is.False);

        second.SetResult(BridgeCommandResult.Success("second result"));
        await Task.Yield();
        dispatcher.Pump();
        Assert.That(started, Does.Not.Contain("barrier"), "A cancellation signal does not release a running call.");
        first.SetCanceled();
        await Task.Yield();
        dispatcher.Pump();

        Assert.That(started, Is.EqualTo(new[] { "first", "second", "references", "status", "barrier", "reflect", "il", "after" }));
        Assert.That(Results(outputA)["same-id"].outcome, Is.EqualTo(ToolOutcome.Cancelled));
        Assert.That(Results(outputB)["same-id"].return_value, Is.EqualTo("second result"));

        Task<BridgeCommandResult> Execute(BridgeCommand command, CancellationToken token)
        {
            var name = command.target!;
            started.Add(name);
            tokens.Add(name, token);
            return name switch
            {
                "first" => first.Task,
                "second" => second.Task,
                _ => Task.FromResult(BridgeCommandResult.Success()),
            };
        }

        static Task Submit(RuntimeBridgeSession session, string id, string type, string target)
            => session.AcceptAsync(id, new() { command_type = type, target = target });

        static Dictionary<string, BridgeCommandResult> Results(MemoryStream output)
            => Encoding.UTF8.GetString(output.ToArray()).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => BridgeProtocol.Deserialize(line)!)
                .Where(message => message.result != null)
                .ToDictionary(message => message.request_id!, message => message.result!);
    }

    static async Task CompletesAsync(Task task)
    {
        using var timeout = new CancellationTokenSource();
        try
        {
            Assert.That(
                await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10), timeout.Token)),
                Is.SameAs(task),
                "The transport must finish without another message or the peer closing."
            );
        }
        finally
        {
            timeout.Cancel();
        }
    }

    sealed class SignaledWriteStream : MemoryStream
    {
        internal readonly TaskCompletionSource<bool> Written = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await base.WriteAsync(buffer, offset, count, cancellationToken);
            Written.TrySetResult(true);
        }
    }

    sealed class DelayedFirstWriteStream : MemoryStream
    {
        internal readonly TaskCompletionSource<bool> Release = new();

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await Release.Task.ConfigureAwait(false);
            await base.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        }
    }

    sealed class BlockingWriteStream : MemoryStream
    {
        readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => completion.Task;

        protected override void Dispose(bool disposing)
        {
            completion.TrySetException(new IOException("The peer closed during the write."));
            base.Dispose(disposing);
        }
    }

    sealed class BlockingReadStream : MemoryStream
    {
        readonly ManualResetEventSlim stopped = new(false);
        internal readonly TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Exited { get; private set; }

        internal BlockingReadStream(string prefix = "") : base(Encoding.UTF8.GetBytes(prefix)) { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            if (read != 0)
                return read;
            Entered.TrySetResult(true);
            stopped.Wait();
            Exited = true;
            throw new ObjectDisposedException(nameof(BlockingReadStream));
        }

        protected override void Dispose(bool disposing)
        {
            stopped.Set();
            base.Dispose(disposing);
        }
    }
}
