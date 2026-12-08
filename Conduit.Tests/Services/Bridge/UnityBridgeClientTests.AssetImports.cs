using Microsoft.Extensions.Logging.Abstractions;

namespace Conduit;

public sealed partial class UnityBridgeClientTests
{
    [Test]
    [Arguments(BridgeCommandTypes.ReimportAssets, false)]
    [Arguments(BridgeCommandTypes.ReimportAssets, true)]
    [Arguments(BridgeCommandTypes.RefreshAssetDatabase, false)]
    public async Task SlowImportReturnsItsOriginalResultAndReleasesTheQueue(string tool, bool delayAck, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-slow-import-");
        try
        {
            await using var bridge = await FakeFifoBridge.StartAsync(project.FullName, 0, holdCommand: !delayAck);
            if (delayAck)
                bridge.HoldBeforeFirstAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var (coordinator, client, logPath) = await ConnectImportCoordinatorAsync(project.FullName, ct);
            var receipt = Guid.NewGuid().ToString();
            int imports = 0;
            bridge.ReplyAfterAck = request =>
            {
                var kind = (string?)request["command"]?["command_type"];
                if (kind == tool)
                    return ++imports == 1 ? BridgeCommandResult.Success(receipt) : BridgeCommandResult.Error("Import repeated");
                return kind == BridgeCommandTypes.Status
                    ? BridgeCommandResult.Success("""{"unity_version":"test"}""")
                    : BridgeCommandResult.Success(kind);
            };

            var activation = TimeSpan.FromMilliseconds(100);
            var recovery = TimeSpan.FromSeconds(1);
            var session = new ProjectSession(project.FullName);
            var queue = new ProjectCommandQueue(NullLogger<ProjectCommandQueue>.Instance, async (work, token) =>
            {
                var id = BridgeIdentifiers.CreateRequestId();
                if (work.Command.CommandType == tool)
                    return (await coordinator.ExecuteAsync(project.FullName, id, work.Command,
                        activation, activation, recovery, activation, token)).Result;
                return (await client.ExecuteCommandAsync(project.FullName, id, work.Command, TestTimeout, null, token)).Result!;
            }, ct);
            var import = Submit(tool);
            try
            {
                var started = bridge.HoldBeforeFirstAck?.Task ?? bridge.CommandStarted;
                await Task.WhenAny(started, import).WaitAsync(TestTimeout, ct);
                if (!started.IsCompleted)
                    throw new InvalidOperationException($"Import finished before the fake Editor received it: {(await import).Diagnostic}");
                var next = Submit(BridgeCommandTypes.Show);
                // The Editor main thread cannot answer status until this synchronous import finishes.
                for (var elapsed = TimeSpan.Zero; elapsed < 2 * recovery; elapsed += activation)
                {
                    await File.AppendAllTextAsync(logPath, "Imported asset\n", ct);
                    await Task.Delay(activation, ct);
                }
                await Assert.That(next.IsCompleted).IsFalse();
                bridge.ReleaseFirstCommand();
                var result = await import.WaitAsync(TestTimeout, ct);
                await Assert.That(result.ReturnValue).IsEqualTo(receipt).Because($"{result.Outcome}: {result.Diagnostic}");
                var following = await next.WaitAsync(TestTimeout, ct);
                await Assert.That(following.ReturnValue).IsEqualTo(BridgeCommandTypes.Show).Because($"{following.Outcome}: {following.Diagnostic}");
                await Assert.That(imports).IsEqualTo(1);
            }
            finally
            {
                bridge.ReleaseFirstCommand();
                queue.Close();
                await queue.Completion.WaitAsync(TestTimeout, ct);
            }

            Task<ToolExecutionResult> Submit(string kind)
                => queue.EnqueueAsync(new(session, new() { CommandType = kind }, ct), ct);
        }
        finally { project.Delete(recursive: true); }
    }

    [Test]
    public async Task QuietUnresponsiveImportStopsWaitingWithoutIssuingAnotherImport(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-stalled-import-");
        try
        {
            await using var bridge = await FakeFifoBridge.StartAsync(project.FullName, 0, holdCommand: true);
            var (coordinator, client, _) = await ConnectImportCoordinatorAsync(project.FullName, ct);
            var activation = TimeSpan.FromMilliseconds(100);
            var wait = coordinator.ExecuteAsync(project.FullName, BridgeIdentifiers.CreateRequestId(),
                new() { CommandType = BridgeCommandTypes.ReimportAssets }, activation, activation,
                TimeSpan.FromSeconds(1), activation, ct);
            var result = await wait.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await Assert.That(result.Result.Outcome).IsEqualTo(ToolOutcome.Timeout).Because(result.Result.Diagnostic!);
            await Assert.That(bridge.CommandStarted.IsCompleted).IsTrue();

            var imports = 0;
            bridge.ReplyAfterAck = request =>
            {
                if ((string?)request["command"]?["command_type"] == BridgeCommandTypes.ReimportAssets)
                    imports++;
                return BridgeCommandResult.Success();
            };
            bridge.ReleaseFirstCommand();
            var next = await client.ExecuteCommandAsync(project.FullName, BridgeIdentifiers.CreateRequestId(),
                new() { CommandType = BridgeCommandTypes.Show }, TestTimeout, null, ct);
            await Assert.That(next.Result?.Outcome).IsEqualTo(ToolOutcome.Success).Because(next.FailureDiagnostic ?? next.Result?.Diagnostic ?? "");
            await Assert.That(imports).IsEqualTo(1);
        }
        finally { project.Delete(recursive: true); }
    }

    [Test]
    public async Task RepeatedBusyStatusDoesNotExtendAQuietImportForever(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-busy-import-");
        try
        {
            await using var bridge = await FakeFifoBridge.StartAsync(project.FullName, 0);
            bridge.WithholdFirstResult = true;
            int statuses = 0, imports = 0;
            bridge.ReplyAfterAck = request =>
            {
                if ((string?)request["command"]?["command_type"] == BridgeCommandTypes.Status)
                {
                    statuses++;
                    return BridgeCommandResult.Success("""{"unity_version":"test","active_command_type":"reimport_assets"}""");
                }
                imports++;
                return BridgeCommandResult.Success();
            };
            var (coordinator, _, _) = await ConnectImportCoordinatorAsync(project.FullName, ct);
            var activation = TimeSpan.FromMilliseconds(100);
            var response = await coordinator.ExecuteAsync(project.FullName, BridgeIdentifiers.CreateRequestId(),
                new() { CommandType = BridgeCommandTypes.ReimportAssets }, activation, TimeSpan.FromSeconds(1),
                activation * 3, activation, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

            await Assert.That(response.Result.Outcome).IsEqualTo(ToolOutcome.Timeout).Because(response.Result.Diagnostic!);
            await Assert.That(statuses).IsGreaterThan(1).Because(response.Result.Diagnostic!);
            await Assert.That(imports).IsEqualTo(1);
        }
        finally { project.Delete(recursive: true); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisconnectedImportNeverExecutesAgain(bool resultAvailable, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-import-reload-");
        try
        {
            await using var bridge = await FakeFifoBridge.StartAsync(project.FullName, 0);
            var (coordinator, _, _) = await ConnectImportCoordinatorAsync(project.FullName, ct);
            var receipt = Guid.NewGuid().ToString();
            var id = BridgeIdentifiers.CreateRequestId();
            int imports = 0;
            bridge.ReplyAfterAck = request =>
            {
                if ((string?)request["message_type"] == BridgeMessageTypes.ResumeCommand && (string?)request["request_id"] == id)
                    return resultAvailable ? BridgeCommandResult.Success(receipt) : BridgeCommandResult.Error("Result no longer available.");
                if ((string?)request["command"]?["command_type"] == BridgeCommandTypes.Status)
                    return BridgeCommandResult.Success("""{"unity_version":"test"}""");
                return ++imports == 1 ? null : BridgeCommandResult.Error("Duplicate import.");
            };

            var response = await coordinator.ExecuteAsync(project.FullName, id,
                new() { CommandType = BridgeCommandTypes.ReimportAssets }, TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(50), ct).WaitAsync(TestTimeout, ct);

            await Assert.That(imports).IsEqualTo(1);
            if (resultAvailable)
                await Assert.That(response.Result.ReturnValue).IsEqualTo(receipt).Because($"{response.Result.Outcome}: {response.Result.Diagnostic}");
            else
            {
                await Assert.That(response.Result.Outcome).IsNotEqualTo(ToolOutcome.Success);
                await Assert.That(response.Result.Diagnostic).IsNotNullOrWhiteSpace();
            }
        }
        finally { project.Delete(recursive: true); }
    }

    static async Task<(RefreshAssetDatabaseRecoveryCoordinator Coordinator, UnityBridgeClient Client, string LogPath)>
        ConnectImportCoordinatorAsync(string project, CancellationToken ct)
    {
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        var probe = await client.ProbeAsync(project, null, TestTimeout, ct);
        await Assert.That(probe.Handshake?.ProjectPath).IsEqualTo(project).Because(probe.FailureDiagnostic ?? "fixture handshake");
        var logPath = Path.Combine(project, "Editor.log");
        var inspector = new UnityProjectEnvironmentInspector();
        inspector.RememberEditorLogPath(project, logPath, null);
        var options = new ConduitOptions { StateDirectoryPath = project };
        var registry = new UnityProjectRegistry(new(options, TimeProvider.System), inspector, options,
            TimeProvider.System, NullLogger<UnityProjectRegistry>.Instance);
        return (new(client, registry, inspector, new(NullLogger<UnitySceneReloadPromptRecovery>.Instance),
            NullLogger<RefreshAssetDatabaseRecoveryCoordinator>.Instance), client, logPath);
    }
}
