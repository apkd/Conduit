using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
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
    public async Task RestartChecksUnsavedScenesEvenWhenOnlyTheBridgeIdentifiesTheEditor(bool cached, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var root = Directory.CreateTempSubdirectory("conduit-restart-");
        try
        {
            var project = root.FullName;
            root.CreateSubdirectory("ProjectSettings");
            root.CreateSubdirectory("Packages");
            File.WriteAllText(Path.Combine(project, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.0f1");
            File.WriteAllText(Path.Combine(project, "Packages", "manifest.json"), """{"dependencies":{"dev.tryfinally.conduit":"file:pkg"}}""");
            if (cached)
                File.WriteAllText(Path.Combine(root.CreateSubdirectory("Temp").FullName, "UnityLockfile"), "");
            var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
            await Assert.That(await client.IsEditorOfflineAsync(project, ct)).IsTrue();
            await using var bridge = await FakeFifoBridge.StartAsync(project, int.MaxValue);
            bridge.ReplyAfterAck = _ => BridgeCommandResult.Success("""{"unity_version":"test","dirty_scenes":["Unsaved"]}""");
            if (cached)
                await client.ProbeAsync(project, null, ct);

            var inspector = new UnityProjectEnvironmentInspector();
            var options = new ConduitOptions { StateDirectoryPath = project };
            var registry = new UnityProjectRegistry(new(options, TimeProvider.System), inspector, options,
                TimeProvider.System, NullLogger<UnityProjectRegistry>.Instance);
            var controller = new UnityEditorProcessController(client, inspector, registry, TimeProvider.System);
            var result = await controller.RestartAsync(project, false, null, null, ct);
            await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.DirtyScene);
            await Assert.That(bridge.ConnectionCount).IsEqualTo(1);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AStatusTimeoutDoesNotDisconnectAnUnrelatedSnippet(bool statusStarted, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = $"/tmp/conduit-request-timeout-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(project, int.MaxValue, holdCommand: true);
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        await client.ProbeAsync(project, null, TestTimeout, ct);
        var first = statusStarted ? Status() : Snippet();
        await bridge.CommandStarted.WaitAsync(ct);
        var second = statusStarted ? Snippet() : Status();
        var snippet = statusStarted ? second : first;
        var status = await (statusStarted ? first : second);
        await Assert.That(status.FailureKind).IsEqualTo(statusStarted ? BridgeRuntimeFailureKind.ResultTimedOut : BridgeRuntimeFailureKind.StartAckTimedOut);
        await Assert.That(snippet.IsCompleted).IsFalse();
        bridge.ReleaseFirstCommand();
        await Assert.That((await snippet).Result?.Outcome).IsEqualTo(ToolOutcome.Success);
        await Assert.That(bridge.ConnectionCount).IsEqualTo(1);

        Task<BridgeClientResult> Status() => client.ExecuteCommandAsync(project, "status", new() { CommandType = BridgeCommandTypes.Status },
            TimeSpan.FromSeconds(2), null, ct);
        Task<BridgeClientResult> Snippet() => client.ExecuteCommandAsync(project, "snippet", new() { CommandType = BridgeCommandTypes.ExecuteCode },
            TestTimeout, null, ct);
    }

    [Test]
    public async Task BridgeCommandSerializesToolUsageIntent(CancellationToken ct)
    {
        var payload = BridgeProtocol.Serialize(
            BridgeMessage.CreateCommand(
                "usage-test",
                new()
                {
                    CommandType = BridgeCommandTypes.Show,
                    TrackUsage = true,
                }
            )
        );
        var command = JsonNode.Parse(payload)?["command"];

        await Assert.That(command?["track_usage"]?.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task ProbeTimeoutWhileWaitingForTheProjectGateReturnsATimeoutResult(CancellationToken ct)
    {
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        var projectPath = $"/tmp/conduit-probe-timeout-{Guid.NewGuid():N}";
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var firstProbe = client.ProbeAsync(
            projectPath,
            processIdHint: null,
            timeout: TestTimeout,
            firstCancellation.Token
        );

        try
        {
            // the first probe holds the gate until cancellation; only the second probe times out
            var secondProbe = await client.ProbeAsync(
                projectPath,
                processIdHint: null,
                timeout: TimeSpan.FromMilliseconds(50),
                ct
            );

            await Assert.That(secondProbe.FailureKind).IsEqualTo(BridgeRuntimeFailureKind.ConnectTimedOut);
            await Assert.That(secondProbe.FailureDiagnostic).Contains("Could not establish a Unity connection");
            await Assert.That(secondProbe.Result).IsNull();
            await Assert.That(firstProbe.IsCompleted).IsFalse();
            await Assert.That(await client.IsEditorOfflineAsync(projectPath, ct)).IsFalse();
        }
        finally
        {
            firstCancellation.Cancel();
            try { await firstProbe; }
            catch (OperationCanceledException) when (firstCancellation.IsCancellationRequested) { }
        }
    }

    [Test]
    public async Task ProbeTreatsProcessIdHintAsAHintNotAFatalLivenessCheck(CancellationToken ct)
    {
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        var projectPath = $"/tmp/conduit-stale-pid-{Guid.NewGuid():N}";

        var result = await client.ProbeAsync(
            projectPath,
            processIdHint: int.MaxValue,
            timeout: TimeSpan.FromMilliseconds(50),
            ct
        );

        await Assert.That(result.FailureKind).IsEqualTo(BridgeRuntimeFailureKind.ConnectTimedOut);
        await Assert.That(result.FailureDiagnostic).Contains("Could not establish a Unity connection");
        await Assert.That(result.FailureDiagnostic).DoesNotContain("exited");
    }

    [Test]
    public async Task BridgeTransportConnectsToDotNetNamedPipeServer(CancellationToken ct)
    {
        // bound both sides while allowing delayed I/O completions on shared CI runners
        var timeout = TestTimeout;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pipeName = $"unity-conduit-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous
        );

        var waitForConnection = server.WaitForConnectionAsync(cancellation.Token);
        await using var transport = await BridgeTransport.ConnectAsync(
            new BridgeEndpointDescriptor { Transport = BridgeTransportKinds.NamedPipe, PipeName = pipeName },
            timeout,
            cancellation.Token
        );

        await waitForConnection;

        await Assert.That(server.IsConnected).IsTrue();
        await Assert.That(transport.IsConnected).IsTrue();

        await transport.DisposeAsync();
        await Assert.That(transport.IsConnected).IsFalse();
    }

    [Test]
    public async Task FifoTransportReadHonorsCancellation(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-fifo-cancellation-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(projectPath, int.MaxValue);
        await using var transport = await BridgeTransport.ConnectAsync(
            BridgeIdentifiers.GetPipeName(projectPath),
            TestTimeout,
            ct
        );
        await transport.WritePayloadAsync(
            BridgeProtocol.Serialize(
                BridgeMessage.CreateHello(new() { ProjectPath = projectPath })
            ),
            ct
        );
        await Assert.That(await transport.ReadLineAsync(ct)).IsNotNull();

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var read = transport.ReadLineAsync(cancellation.Token);
        cancellation.Cancel();
        var cancelled = false;
        try
        {
            await read;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            cancelled = true;
        }

        await Assert.That(cancelled).IsTrue();
    }

    [Test]
    public async Task ExecuteCommandIgnoresHandshakeProcessIdThatIsNotVisible(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-invisible-pid-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(projectPath, int.MaxValue);
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);

        var result = await client.ExecuteCommandAsync(
            projectPath,
            BridgeIdentifiers.CreateRequestId(),
            new() { CommandType = BridgeCommandTypes.Status },
            TestTimeout,
            processIdHint: null,
            ct
        );

        await Assert.That(result.FailureKind).IsNull();
        await Assert.That(result.Result?.Outcome).IsEqualTo(ToolOutcome.Success);
    }

    [Test]
    public async Task ExecuteCommandReadsCoalescedFifoResponses(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-coalesced-response-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(
            projectPath,
            int.MaxValue,
            coalesceCommandResponses: true
        );
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);

        var result = await client.ExecuteCommandAsync(
            projectPath,
            BridgeIdentifiers.CreateRequestId(),
            new() { CommandType = BridgeCommandTypes.Status },
            TestTimeout,
            processIdHint: null,
            ct
        );

        await Assert.That(result.FailureKind).IsNull();
        await Assert.That(result.Result?.Outcome).IsEqualTo(ToolOutcome.Success);
    }

    [Test]
    public async Task IdleRemoteCloseInvalidatesTheCachedHandshake(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-idle-close-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(projectPath, int.MaxValue, holdConnection: true);
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        var result = await client.ExecuteCommandAsync(
            projectPath,
            BridgeIdentifiers.CreateRequestId(),
            new() { CommandType = BridgeCommandTypes.Status },
            TestTimeout,
            processIdHint: null,
            ct
        );

        await Assert.That(result.Result?.Outcome).IsEqualTo(ToolOutcome.Success);
        await Assert.That(client.TryGetLiveHandshake(projectPath, out _)).IsTrue();
        bridge.CloseConnection();
        while (client.TryGetLiveHandshake(projectPath, out _))
            await Task.Delay(10, ct);

        await Assert.That(client.TryGetLiveHandshake(projectPath, out _)).IsFalse();
    }

    [Test]
    public async Task StatusCompletesWhileAnotherCommandIsStillRunning(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-multiplex-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(
            projectPath,
            int.MaxValue,
            multiplexCommands: true
        );
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        var longCommand = client.ExecuteCommandAsync(
            projectPath,
            "long-command",
            new() { CommandType = BridgeCommandTypes.RunTestsEditMode },
            TestTimeout,
            processIdHint: null,
            ct
        );

        await bridge.CommandStarted.WaitAsync(ct);
        var status = client.ExecuteCommandAsync(
            projectPath,
            "concurrent-status",
            new() { CommandType = BridgeCommandTypes.Status },
            TestTimeout,
            processIdHint: null,
            ct
        );

        await bridge.ConcurrentCommandCompleted.WaitAsync(ct);
        var statusResult = await status.WaitAsync(ct);
        await Assert.That(statusResult.Result?.Outcome).IsEqualTo(ToolOutcome.Success);
        await Assert.That(longCommand.IsCompleted).IsFalse();

        bridge.ReleaseFirstCommand();
        await Assert.That((await longCommand).Result?.Outcome).IsEqualTo(ToolOutcome.Success);
        await Assert.That(bridge.ConnectionCount).IsEqualTo(1);
    }

    [Test]
    public async Task AcknowledgedTestCanFinishBeyondItsConnectionDeadline(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-test-deadline-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(projectPath, int.MaxValue, holdCommand: true);
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        await client.ProbeAsync(projectPath, null, TestTimeout, ct);
        var deadline = TimeSpan.FromSeconds(1);
        var run = client.ExecuteCommandAsync(projectPath, "long-run",
            new() { CommandType = BridgeCommandTypes.RunTestsEditMode }, deadline, null, ct, waitForCompletion: true);
        await bridge.CommandStarted.WaitAsync(ct);
        await Task.Delay(deadline + TimeSpan.FromMilliseconds(100), ct);
        bridge.ReleaseFirstCommand();
        await Assert.That((await run).Result?.Outcome).IsEqualTo(ToolOutcome.Success);
    }

    [Test]
    [Arguments(BridgeCommandTypes.PlayMode)]
    [Arguments(BridgeCommandTypes.EditMode)]
    public async Task ModeChangeRecoversItsCompletedResultFromAV10Editor(string tool, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-v10-mode-");
        try
        {
            var settings = project.CreateSubdirectory("ProjectSettings");
            File.WriteAllText(Path.Combine(settings.FullName, "ProjectVersion.txt"), "m_EditorVersion: 6000.0.0f1");
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Command = "dotnet",
                Arguments = [typeof(UnityTools).Assembly.Location, "--log-file", Path.Combine(project.FullName, "server.log")],
                EnvironmentVariables = new Dictionary<string, string?> { [ConduitEnvironment.Prefix + "StateDirectoryPath"] = project.FullName },
            }), cancellationToken: ct);
            await using var bridge = await FakeFifoBridge.StartAsync(project.FullName, 0, handshakeProtocolVersion: 10);
            var completed = new Dictionary<string, BridgeCommandResult>();
            bridge.ReplyAfterAck = request =>
            {
                // In v10 only snippets have a resume frame; modes reattach by command type and original ID.
                if ((string?)request["message_type"] != "command" || (string?)request["command"]?["command_type"] != tool)
                    return BridgeCommandResult.Error("Not a matching mode command.");
                var id = (string)request["request_id"]!;
                if (completed.TryGetValue(id, out var cached))
                    return cached;
                completed.Add(id, BridgeCommandResult.Success(Guid.NewGuid().ToString("N")));
                return null;
            };
            var result = await client.CallToolAsync(tool, new Dictionary<string, object?> { ["projectPath"] = project.FullName }, cancellationToken: ct);

            await Assert.That(result.IsError == true).IsFalse();
            await Assert.That(completed.Count).IsEqualTo(1);
            await Assert.That(((TextContentBlock)result.Content.Single()).Text).Contains(completed.Values.Single().ReturnValue!);
        }
        finally { project.Delete(recursive: true); }
    }

    [Test]
    public async Task IdempotentCommandReconnectsOnceAfterDisconnect(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-idempotent-retry-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(
            projectPath,
            int.MaxValue,
            disconnectFirstCommand: true
        );
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        var result = await client.ExecuteIdempotentCommandAsync(
            projectPath,
            "idempotent-read",
            new() { CommandType = BridgeCommandTypes.CompilationReferences },
            TestTimeout,
            ct
        );

        await Assert.That(result.Result?.Outcome).IsEqualTo(ToolOutcome.Success);
        await Assert.That(bridge.ConnectionCount).IsEqualTo(2);
    }
}
