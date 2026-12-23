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
    public async Task RestartRequiresTheSameCallerAndOptionsAndRechecksDirtyScenes(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = UnityRestartAndPreflightPolicyTests.CreateRestartProject();
        using var editor = UnityRestartAndPreflightPolicyTests.StartWaitingEditor(project, UnityEditorLogProbe.GetRestartLogPath(project));
        try
        {
            // Block a real launch after the authorized shutdown of the stand-in Editor.
            using var claimed = File.Create(Path.Combine(project, "Temp", "UnityLockfile"));
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Command = "dotnet",
                Arguments = [typeof(UnityTools).Assembly.Location, "--log-file", Path.Combine(project, "server.log"), "--client-side-timeout", "60"],
                EnvironmentVariables = new Dictionary<string, string?> { [ConduitEnvironment.Prefix + "StateDirectoryPath"] = project },
            }), cancellationToken: ct);
            await using var bridge = await FakeFifoBridge.StartAsync(project, editor.Id);
            var schema = (await client.ListToolsAsync(cancellationToken: ct))
                .Single(tool => tool.Name == BridgeCommandTypes.Restart).ProtocolTool.InputSchema;
            await Assert.That(schema.GetProperty("properties").TryGetProperty("request", out _)).IsFalse();

            var dirty = false;
            bridge.ReplyAfterAck = request =>
            {
                if (request["command"]!["command_type"]!.GetValue<string>() != BridgeCommandTypes.Restart)
                    return BridgeCommandResult.Success(dirty
                        ? """{"unity_version":"test","dirty_scenes":["Unsaved"]}""" : """{"unity_version":"test"}""");

                editor.StandardInput.Close(); // let the stand-in exit normally rather than by signal
                return null;
            };
            await ExpectPrompt("a", "s");
            await ExpectPrompt("b", "s");
            await ExpectPrompt("a", "other");
            await ExpectPrompt("a", "s", "-different");
            await ExpectPrompt("a", "s", value: null);
            dirty = true;
            var blocked = await Call("a", "s");
            await Assert.That(blocked.IsError).IsTrue();
            await Assert.That(((TextContentBlock)blocked.Content.Single()).Text).Contains("Unsaved");
            await Assert.That(editor.HasExited).IsFalse();
            dirty = false;
            await ExpectPrompt("a", "s");
            var replaced = await Call("a", "s", reverse: true);
            await Assert.That(editor.HasExited).IsTrue();
            await Assert.That(editor.ExitCode).IsZero();
            await Assert.That(((TextContentBlock)replaced.Content.Single()).Text).Contains("opened the project first");

            async Task ExpectPrompt(string thread, string session, string arg = "-batchmode", string? value = "")
            {
                var response = await Call(thread, session, arg, value);
                var text = ((TextContentBlock)response.Content.Single()).Text;
                await Assert.That(response.IsError == true).IsFalse().Because(text);
                await Assert.That(text).Contains(BridgeCommandTypes.RefreshAssetDatabase);
                await Assert.That(editor.HasExited).IsFalse();
            }

            async Task<CallToolResult> Call(string thread, string session, string arg = "-batchmode", string? value = "", bool reverse = false)
                => await client.CallToolAsync(new CallToolRequestParams
                {
                    Name = BridgeCommandTypes.Restart,
                    Meta = new() { ["threadId"] = thread, ["sessionId"] = session },
                    Arguments = new Dictionary<string, JsonElement>
                    {
                        ["projectPath"] = JsonSerializer.SerializeToElement(project),
                        ["editorArguments"] = JsonSerializer.SerializeToElement(new[] { arg }),
                        ["environmentVariables"] = JsonSerializer.SerializeToElement(reverse
                            ? new Dictionary<string, string?> { ["B"] = null, ["A"] = value }
                            : new Dictionary<string, string?> { ["A"] = value, ["B"] = null }),
                    },
                }, ct);
        }
        finally
        {
            if (!editor.HasExited)
            {
                editor.Kill();
                editor.WaitForExit();
            }
            Directory.Delete(project, recursive: true);
        }
    }

    [Test]
    public async Task RestartRejectsAStatusFromAnotherProcess(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = UnityRestartAndPreflightPolicyTests.CreateRestartProject();
        using var editor = UnityRestartAndPreflightPolicyTests.StartWaitingEditor(project, UnityEditorLogProbe.GetRestartLogPath(project));
        try
        {
            var controller = UnityRestartAndPreflightPolicyTests.CreateRestartController(project, TimeProvider.System, out _);
            await using var bridge = await FakeFifoBridge.StartAsync(project, Environment.ProcessId);
            bridge.ReplyAfterAck = _ => BridgeCommandResult.Success("""{"unity_version":"test"}""");

            var result = await controller.RestartAsync(project, false, null, null, ct);
            await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
            await Assert.That(result.RestartPrompt).IsNull();
            await Assert.That(editor.HasExited).IsFalse();
        }
        finally
        {
            editor.StandardInput.Close();
            await editor.WaitForExitAsync(ct);
            Directory.Delete(project, recursive: true);
        }
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task RestartOnlyForcesShutdownAfterAnUnansweredQuitAndFullGracePeriod(
        bool dirty, bool cancel, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = UnityRestartAndPreflightPolicyTests.CreateRestartProject();
        using var editor = UnityRestartAndPreflightPolicyTests.StartWaitingEditor(project, UnityEditorLogProbe.GetRestartLogPath(project));
        try
        {
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
            var controller = UnityRestartAndPreflightPolicyTests.CreateRestartController(project, clock, out _);
            await using var bridge = await FakeFifoBridge.StartAsync(project, editor.Id);
            var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.ReplyAfterAck = request =>
            {
                if (request["command"]!["command_type"]!.GetValue<string>() == BridgeCommandTypes.Status)
                    return BridgeCommandResult.Success("""{"unity_version":"test"}""");

                requested.SetResult();
                return dirty ? new() { outcome = ToolOutcome.DirtyScene } : null;
            };

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var restart = controller.RestartAsync(project, false, null, null, stop.Token,
                confirmed: new(new(editor.Id, editor.StartTime)));
            await requested.Task.WaitAsync(ct);
            // a replacement claims the project while the old Editor is shutting down
            using var claim = File.Create(Path.Combine(project, "Temp", "UnityLockfile"));
            if (cancel)
                stop.Cancel();
            else if (!dirty)
                clock.Advance(UnityToolTimeouts.RestartShutdownGracePeriod);

            var result = await restart.WaitAsync(ct);
            await Assert.That(editor.HasExited).IsEqualTo(!dirty && !cancel);
            await Assert.That(result.Outcome).IsEqualTo(dirty ? ToolOutcome.DirtyScene : cancel ? ToolOutcome.Cancelled : ToolOutcome.NotConnected);
            if (!dirty && !cancel)
                await Assert.That(result.Diagnostic!).Contains("opened the project first");
        }
        finally
        {
            editor.StandardInput.Close();
            await editor.WaitForExitAsync(ct);
            Directory.Delete(project, recursive: true);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task RestartProtectsUnidentifiedEditorsEvenWithoutAnActiveProjectLock(bool cached, bool dirty, CancellationToken ct)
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
            bridge.ReplyAfterAck = _ => BridgeCommandResult.Success(dirty
                ? """{"unity_version":"test","dirty_scenes":["Unsaved"]}""" : """{"unity_version":"test"}""");
            if (cached)
                await client.ProbeAsync(project, null, ct);

            var inspector = new UnityProjectEnvironmentInspector();
            var options = new ConduitOptions { StateDirectoryPath = project };
            var registry = new UnityProjectRegistry(new(options, TimeProvider.System), inspector, options,
                TimeProvider.System, NullLogger<UnityProjectRegistry>.Instance);
            var controller = new UnityEditorProcessController(client, inspector, registry, TimeProvider.System);
            var result = await controller.RestartAsync(project, false, null, null, ct);
            await Assert.That(result.Outcome).IsEqualTo(dirty ? ToolOutcome.DirtyScene : ToolOutcome.NotConnected);
            await Assert.That(result.RestartPrompt).IsNull();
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
            await Assert.That(secondProbe.FailureDiagnostic).Contains("Could not connect to Unity");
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
        await Assert.That(result.FailureDiagnostic).Contains("Could not connect to Unity");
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

    static Task<McpClient> StartEditorClientAsync(DirectoryInfo project, CancellationToken ct, params string[] arguments)
    {
        var settings = project.CreateSubdirectory("ProjectSettings");
        File.WriteAllText(Path.Combine(settings.FullName, "ProjectVersion.txt"), "m_EditorVersion: 6000.0.0f1");
        return McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Command = "dotnet",
            Arguments = [typeof(UnityTools).Assembly.Location, "--log-file", Path.Combine(project.FullName, "server.log"), .. arguments],
            EnvironmentVariables = new Dictionary<string, string?> { [ConduitEnvironment.Prefix + "StateDirectoryPath"] = project.FullName },
        }), cancellationToken: ct);
    }

    [Test]
    public async Task RecordingAudioReachesOnlyStartWithoutCompilingASnippet(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-record-audio-");
        try
        {
            await using var client = await StartEditorClientAsync(project, ct);
            await using var bridge = await FakeFifoBridge.StartAsync(project.FullName, 0);
            bridge.ReplyAfterAck = request =>
            {
                var command = BridgeProtocol.Deserialize(request.ToJsonString())!.Command!;
                if (command is not { CommandType: BridgeCommandTypes.RecordSession, Snippet: null, Artifacts.Length: 0 })
                    return BridgeCommandResult.Error("Expected a recording command without compiled code.");

                return command.Args switch
                {
                    ["action=start", ..] when command.Args.Contains("audio=true") => BridgeCommandResult.Success("automatic"),
                    ["action=start", ..] when command.Args.Contains("audio=false") => BridgeCommandResult.Success("silent"),
                    ["action=status"] => BridgeCommandResult.Success(),
                    ["action=stop", "poll"] => BridgeCommandResult.Success("legacy stop result"),
                    ["action=poll"] => BridgeCommandResult.Success("""{"id":"a","pending":false,"message":"done"}"""),
                    _ => BridgeCommandResult.Error("Unexpected recording options."),
                };
            };

            await Assert.That(await Record("start", true)).IsEqualTo("automatic");
            await Assert.That(await Record("stop", false)).IsEqualTo("legacy stop result");
            await Assert.That(await Record("start", false)).IsEqualTo("silent");
            await Record("status", true);
            await Record("stop", true);
            await Record("wait", false);

            async Task<string> Record(string action, bool audio)
            {
                var result = await client.CallToolAsync(BridgeCommandTypes.Record, new Dictionary<string, object?>
                {
                    ["projectPath"] = project.FullName, ["action"] = action, ["audio"] = audio,
                }, cancellationToken: ct);
                var text = ((TextContentBlock)result.Content.Single()).Text;
                await Assert.That(result.IsError == true).IsFalse().Because(text);
                return text;
            }
        }
        finally { project.Delete(recursive: true); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RecordingStopReleasesTheQueueBeforeFinalization(bool withholdStopReply, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-record-stop-");
        try
        {
            await using var client = await StartEditorClientAsync(project, ct, "--client-side-timeout", withholdStopReply ? "4" : "60");
            await using var bridge = await FakeFifoBridge.StartAsync(project.FullName, 0);
            bridge.WithholdFirstResult = withholdStopReply;
            var statusSeen = false;
            var stops = 0;
            bridge.ReplyAfterAck = request =>
            {
                var command = BridgeProtocol.Deserialize(request.ToJsonString())!.Command;
                if (command?.Args is ["action=status"])
                {
                    statusSeen = true;
                    return BridgeCommandResult.Success("finalizing");
                }

                return command switch
                {
                    { Args: ["action=stop", "poll"] } when ++stops == 1 => Pending(),
                    { Args: ["action=poll"], Target: "a" } => statusSeen
                        ? BridgeCommandResult.Success("""{"id":"a","pending":false,"message":"saved"}""")
                        : Pending(),
                    _ => BridgeCommandResult.Error("Expected one stop followed by observations of the same recording."),
                };
            };

            var stopping = Record("stop");
            await bridge.CommandStarted.WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (withholdStopReply)
                await Assert.That((await stopping.WaitAsync(TimeSpan.FromSeconds(10), ct)).IsError).IsTrue();

            var status = await Record("status").WaitAsync(TimeSpan.FromSeconds(10), ct);
            await Assert.That(status.IsError == true).IsFalse();
            await Assert.That(statusSeen).IsTrue();
            if (withholdStopReply)
                await Assert.That(bridge.CommandCount).IsEqualTo(2); // No replay or cancel packet for a mutation.
            else
            {
                var result = await stopping.WaitAsync(TimeSpan.FromSeconds(10), ct);
                await Assert.That(((TextContentBlock)result.Content.Single()).Text).IsEqualTo("saved");
            }
            await Assert.That(stops).IsEqualTo(1);

            static BridgeCommandResult Pending() =>
                BridgeCommandResult.Success("""{"id":"a","pending":true,"message":"finalizing"}""");

            Task<CallToolResult> Record(string action) => client.CallToolAsync(BridgeCommandTypes.Record,
                new Dictionary<string, object?> { ["projectPath"] = project.FullName, ["action"] = action }, cancellationToken: ct).AsTask();
        }
        finally { project.Delete(recursive: true); }
    }

    [Test]
    public async Task BurstSearchAndContinuationReachTheEditorWithoutOverridingTheReferenceCpu(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-burst-");
        try
        {
            await using var client = await StartEditorClientAsync(project, ct);
            await using var bridge = await FakeFifoBridge.StartAsync(project.FullName, 0);
            var function = $"b:{Guid.NewGuid():N}/Execute";
            var continuation = function + "@315";
            const string pattern = "f(add|mul)";
            const int limit = 12;
            bridge.ReplyAfterAck = request =>
            {
                var command = BridgeProtocol.Deserialize(request.ToJsonString())!.Command!;
                // The Editor needs empty slots to distinguish omitted options from explicit overrides.
                return (command.Target, command.Args) switch
                {
                    ("MoveJob", ["armv8", "", "Move.cs:87", "false", ""]) => BridgeCommandResult.Success(function),
                    (_, ["", "code", pattern, "true", var lines]) when command.Target == function
                        && int.TryParse(lines, out var count) && count == limit
                        => BridgeCommandResult.Success(continuation),
                    (_, ["", "", "", "false", ""]) when command.Target == continuation => BridgeCommandResult.Success("next page"),
                    _ => BridgeCommandResult.Error("Unexpected Burst query."),
                };
            };

            var reference = await Browse(new() { ["target"] = "MoveJob", ["cpu"] = "armv8", ["find"] = "Move.cs:87" });
            var next = await Browse(new()
            {
                ["target"] = reference, ["view"] = "code", ["find"] = pattern, ["regex"] = true, ["limit"] = limit,
            });
            await Assert.That(await Browse(new() { ["target"] = next })).IsEqualTo("next page");

            async Task<string> Browse(Dictionary<string, object?> args)
            {
                args["projectPath"] = project.FullName;
                var result = await client.CallToolAsync(BridgeCommandTypes.ViewBurstAsm, args, cancellationToken: ct);
                var text = ((TextContentBlock)result.Content.Single()).Text;
                await Assert.That(result.IsError == true).IsFalse().Because(text);
                return text;
            }
        }
        finally { project.Delete(recursive: true); }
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
            await using var client = await StartEditorClientAsync(project, ct);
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

    [Test]
    public async Task SynchronousTestRunReattachesAcrossRepeatedDomainReloads(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-test-reloads-");
        try
        {
            await using var client = await StartEditorClientAsync(project, ct, "--client-side-timeout", "60");
            // the test host stands in for the live Editor process that owns the run.
            await using var bridge = await FakeFifoBridge.StartAsync(project.FullName, Environment.ProcessId);
            var runs = new HashSet<string>();
            var reloads = 3;
            bridge.ReplyAfterAck = request =>
            {
                if ((string?)request["command"]?["command_type"] != BridgeCommandTypes.RunTestsEditMode)
                    return BridgeCommandResult.Success();
                runs.Add((string)request["request_id"]!);
                return reloads-- > 0 ? null : BridgeCommandResult.Error("1 test failed.");
            };
            var result = await client.CallToolAsync(BridgeCommandTypes.RunTestsEditMode,
                new Dictionary<string, object?> { ["projectPath"] = project.FullName }, cancellationToken: ct);

            await Assert.That(runs.Count).IsEqualTo(1);
            await Assert.That(reloads).IsLessThan(0);
            await Assert.That(((TextContentBlock)result.Content.Single()).Text).Contains("1 test failed.");
        }
        finally { project.Delete(recursive: true); }
    }
}
