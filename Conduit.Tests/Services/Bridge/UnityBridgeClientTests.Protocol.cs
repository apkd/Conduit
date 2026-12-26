using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Conduit;

public sealed partial class UnityBridgeClientTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InterruptedSendDisconnectsBeforeQueuedWriter(bool cancel, CancellationToken ct)
    {
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        await using var transport = new BridgeTransport(
            async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null;
            },
            async (_, token) =>
            {
                Interlocked.Increment(ref writes);
                writing.TrySetResult();
                await release.Task.WaitAsync(token);
            },
            static () => true,
            static () => ValueTask.CompletedTask
        );
        await using var connection = new BridgeClientConnection(transport, new(), NullLogger<UnityBridgeClient>.Instance);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var interrupted = connection.SendCommandAsync("interrupted", new(), cancellation.Token);
        await writing.Task.WaitAsync(ct);
        var queued = connection.SendCommandAsync("queued", new(), ct);

        if (cancel)
        {
            cancellation.Cancel();
            await Assert.That(async () => await interrupted).Throws<OperationCanceledException>();
            release.TrySetResult();
        }
        else
        {
            release.SetException(new IOException("The peer closed during a write."));
            await Assert.That((await interrupted)?.FailureKind).IsEqualTo(BridgeRuntimeFailureKind.SendFailed);
        }

        await Assert.That((await queued)?.FailureKind).IsEqualTo(BridgeRuntimeFailureKind.SendFailed);
        await Assert.That(connection.IsConnected).IsFalse();
        await Assert.That(writes).IsEqualTo(1);
    }

    [Test]
    public async Task CancellationWhileWaitingForWriterPreservesConnection(CancellationToken ct)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        await using var transport = new BridgeTransport(
            async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null;
            },
            async (_, token) =>
            {
                Interlocked.Increment(ref writes);
                await release.Task.WaitAsync(token);
            },
            static () => true,
            static () => ValueTask.CompletedTask
        );
        await using var connection = new BridgeClientConnection(transport, new(), NullLogger<UnityBridgeClient>.Instance);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var active = connection.SendCommandAsync("active", new(), ct);
        var queued = connection.SendCommandAsync("queued", new(), cancellation.Token);
        var snippet = connection.SendCommandAsync("snippet", new() { CommandType = BridgeCommandTypes.ExecuteCode },
            ct, cancelBeforeSend: cancellation.Token);

        cancellation.Cancel();
        await Assert.That(async () => await queued).Throws<OperationCanceledException>();
        release.SetResult();

        await Assert.That(await active).IsNull();
        await Assert.That((await snippet)?.Result?.Outcome).IsEqualTo(ToolOutcome.Cancelled);
        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(writes).IsEqualTo(1);
    }

    [Test]
    public async Task ProcessExitSupersedesAConcurrentResultDisconnect(CancellationToken ct)
    {
        var disconnected = BridgeClientResult.Failure(
            new(),
            BridgeRuntimeFailureKind.ResultDisconnected,
            "disconnected",
            commandSent: true
        );
        var processExited = BridgeClientResult.Failure(
            new(),
            BridgeRuntimeFailureKind.ProcessExited,
            "process exited",
            commandSent: true
        );
        var processExit = new TaskCompletionSource<BridgeClientResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var resolution = UnityBridgeClient.PreferProcessExitAsync(
            disconnected,
            processExit.Task,
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider()
        );
        await Assert.That(resolution.IsCompleted).IsFalse();
        processExit.SetResult(processExited);

        await Assert.That((await resolution).FailureKind).IsEqualTo(BridgeRuntimeFailureKind.ProcessExited);
    }

    [Test]
    public async Task ResultDisconnectSurvivesWhenProcessExitIsNotConfirmed(CancellationToken ct)
    {
        var disconnected = BridgeClientResult.Failure(
            new(),
            BridgeRuntimeFailureKind.ResultDisconnected,
            "disconnected",
            commandSent: true
        );
        var processExit = new TaskCompletionSource<BridgeClientResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var resolution = UnityBridgeClient.PreferProcessExitAsync(disconnected, processExit.Task, clock);
        await Assert.That(resolution.IsCompleted).IsFalse();

        clock.Advance(TimeSpan.FromMinutes(1));

        await Assert.That((await resolution).FailureKind).IsEqualTo(BridgeRuntimeFailureKind.ResultDisconnected);
        await Assert.That(processExit.Task.IsCompleted).IsFalse();
    }

    [Test]
    public async Task OlderUnityProtocolReturnsATerminalCompatibilityDiagnostic(CancellationToken ct) =>
        await AssertProtocolMismatchAsync(
            BridgeProtocol.Version - 1,
            $"The MCP package in Unity (protocol {BridgeProtocol.Version - 1}) is older than the MCP server (protocol {BridgeProtocol.Version}).",
            ct
        );

    [Test]
    public async Task NewerUnityProtocolReturnsATerminalCompatibilityDiagnostic(CancellationToken ct) =>
        await AssertProtocolMismatchAsync(
            BridgeProtocol.Version + 1,
            $"The MCP server (protocol {BridgeProtocol.Version}) is older than the MCP package in Unity (protocol {BridgeProtocol.Version + 1}).",
            ct
        );

    [Test]
    [Arguments(BridgeCommandTypes.RunTestsEditMode)]
    [Arguments(BridgeCommandTypes.ExecuteCode)]
    [Arguments(BridgeCommandTypes.DiscardScenes)]
    public async Task CancellingARequestSendsCancellationAndWaitsForUnityToFinish(string commandType, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-cancel-test-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(
            projectPath,
            int.MaxValue,
            waitForCancellation: true
        );
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        using var cancellation = new CancellationTokenSource();

        var execution = client.ExecuteCommandAsync(
            projectPath,
            "cancel-test-request",
            new() { CommandType = commandType },
            TestTimeout,
            processIdHint: null,
            ct,
            cancellation.Token
        );

        await bridge.CommandStarted.WaitAsync(ct);
        cancellation.Cancel();
        var result = await execution.WaitAsync(ct);

        await Assert.That(
            await bridge.CancelledRequestId.WaitAsync(ct)
        ).IsEqualTo("cancel-test-request");
        await Assert.That(result.FailureKind).IsNull();
        await Assert.That(result.Result?.Outcome).IsEqualTo(ToolOutcome.Cancelled);
    }

    [Test]
    public async Task TimedOutDiscardWithdrawsTheAcknowledgedRequest(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var project = $"/tmp/conduit-discard-timeout-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(project, int.MaxValue, waitForCancellation: true);
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        await client.ProbeAsync(project, null, TestTimeout, ct);
        var result = await client.ExecuteCommandAsync(project, "discard", new() { CommandType = BridgeCommandTypes.DiscardScenes },
            TimeSpan.FromSeconds(2), null, ct);

        await Assert.That(result.FailureKind).IsEqualTo(BridgeRuntimeFailureKind.ResultTimedOut);
        await Assert.That(await bridge.CancelledRequestId.WaitAsync(ct)).IsEqualTo("discard");
    }

    [Test]
    public async Task AlreadyCancelledDiscardDoesNotReachUnity(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var project = $"/tmp/conduit-cancelled-discard-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(project, int.MaxValue);
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        var result = await client.ExecuteCommandAsync(project, "discard", new() { CommandType = BridgeCommandTypes.DiscardScenes },
            TestTimeout, null, ct, commandCancellation: new(canceled: true));

        await Assert.That(result.Result?.Outcome).IsEqualTo(ToolOutcome.Cancelled);
        await Assert.That(bridge.CommandCount).IsEqualTo(0);
    }

    [Test]
    public async Task PlayerHandshakeHasNoTimeForItsScripts(CancellationToken ct)
    {
        // a player leaves the fields empty that only an Editor fills
        const string payload =
            """
            {"protocol_version":10,"message_type":"hello","project":{"project_path":"","process_id":12,"endpoint_kind":"player","session_instance_id":"session","last_seen_utc":"2026-12-24T00:04:37.1018760+00:00","scripts_loaded_utc":""}}
            """;

        var project = BridgeProtocol.Deserialize(payload)?.Project;

        await Assert.That(project?.ProcessId).IsEqualTo(12);
        await Assert.That(project!.LastSeenUtc.Year).IsEqualTo(2026);
        await Assert.That(project.ScriptsLoadedUtc).IsEqualTo(default(DateTimeOffset));
    }

    [Test]
    public async Task ReceivePumpRoutesCommandStartedWhenTransportLivenessProbeIsFalse(CancellationToken ct)
    {
        var requestId = BridgeIdentifiers.CreateRequestId();
        var payload = BridgeProtocol.Serialize(BridgeMessage.CreateCommandStarted(requestId));
        var read = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCount = 0;
        await using var transport = new BridgeTransport(
            async ct =>
            {
                if (Interlocked.Increment(ref readCount) == 1)
                    return await read.Task.WaitAsync(ct);

                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return null;
            },
            static (_, _) => Task.CompletedTask,
            static () => false,
            static () => ValueTask.CompletedTask
        );
        await using var connection = new BridgeClientConnection(
            transport,
            new()
            {
                ProjectPath = "/tmp/conduit-readable-disconnected",
                EditorProcessId = 0,
                SessionInstanceId = "test",
            },
            NullLogger<UnityBridgeClient>.Instance
        );
        var pending = connection.RegisterRequest(requestId, BridgeCommandTypes.Status);
        pending.MarkSent();
        read.SetResult(payload);

        var outcome = await connection.WaitForCommandStartedAsync(
            pending,
            ct,
            ct
        );

        await Assert.That(outcome.Failure).IsNull();
        await Assert.That(outcome.FinalResult).IsNull();
    }

    [Test]
    public async Task IdleEditorConnectionIsReplacedBeforeUnityClosesIt(CancellationToken ct)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var transport = new BridgeTransport(
            static async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null;
            },
            static (_, _) => Task.CompletedTask, static () => true, static () => ValueTask.CompletedTask);
        await using var connection = new BridgeClientConnection(
            transport, new(), NullLogger<UnityBridgeClient>.Instance, clock: clock);
        var almostIdle = TimeSpan.FromSeconds(BridgeContract.IdleCloseSeconds) * 0.6;

        clock.Advance(almostIdle);
        await connection.SendCommandAsync("first", new() { CommandType = BridgeCommandTypes.Status }, ct);
        clock.Advance(almostIdle);
        await Assert.That(connection.CanTakeRequest).IsTrue();

        var pending = connection.RegisterRequest("long", BridgeCommandTypes.RunTestsEditMode);
        clock.Advance(almostIdle);
        await Assert.That(connection.CanTakeRequest).IsTrue(); // Unity keeps a connection with work open
        connection.RemoveRequest("long", pending);
        await Assert.That(connection.CanTakeRequest).IsFalse();
    }
}
