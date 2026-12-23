using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Conduit;

public sealed partial class UnityBridgeClientTests
{
    [Test]
    public async Task CompilationReferencesAreSingleFlightWithinAUnitySession(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-reference-cache-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(projectPath, int.MaxValue, holdCommand: true);
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        var compiler = new SnippetCompiler(client);

        var first = compiler.GetReferencePathsAsync(projectPath, ct);
        await bridge.CommandStarted.WaitAsync(ct);
        var second = compiler.GetReferencePathsAsync(projectPath, ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var detached = compiler.GetReferencePathsAsync(projectPath, cancel.Token);
        cancel.Cancel();
        await Assert.That(async () => await detached).Throws<OperationCanceledException>();
        bridge.ReleaseFirstCommand();
        var results = await Task.WhenAll(first, second);

        await Assert.That(results.All(static result => result.Failure is null)).IsTrue();
        await Assert.That(bridge.CommandCount).IsEqualTo(1);
    }

    [Test]
    public async Task NewUnitySessionRefetchesCompilationReferences(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-reference-session-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(
            projectPath,
            int.MaxValue,
            changeSessionOnReconnect: true,
            holdConnection: true
        );
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        var compiler = new SnippetCompiler(client);

        var first = await compiler.GetReferencePathsAsync(projectPath, ct);
        await Assert.That(first.Failure).IsNull();
        var oldDetour = first.ReferenceSet!.GetDetourCache();

        // model a real reload/peer close instead of relying on reference requests to close the connection.
        bridge.CloseConnection();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (client.TryGetLiveHandshake(projectPath, out _))
            await Task.Delay(10, timeout.Token);

        var stale = await client.ExecuteCommandAsync(
            projectPath, BridgeIdentifiers.CreateRequestId(),
            new() { CommandType = BridgeCommandTypes.ExecuteCode },
            TestTimeout, null, ct, expectedSessionId: first.SessionInstanceId);
        await Assert.That(stale.FailureKind).IsEqualTo(BridgeRuntimeFailureKind.SessionChanged);
        await Assert.That(stale.CommandSent).IsFalse();
        await Assert.That(bridge.CommandCount).IsEqualTo(1);

        var second = await compiler.GetReferencePathsAsync(projectPath, ct);
        await Assert.That(second.Failure).IsNull();
        await Assert.That(second.SessionInstanceId != first.SessionInstanceId).IsTrue();
        await Assert.That(ReferenceEquals(first.ReferenceSet, second.ReferenceSet)).IsFalse();
        await Assert.That(ReferenceEquals(oldDetour, second.ReferenceSet!.GetDetourCache())).IsFalse();
        // a caller holding the old snapshot can still use it; replacement does not dispose it underneath work.
        await Assert.That(oldDetour.SessionInstanceId).IsEqualTo(first.SessionInstanceId);
        await Assert.That(bridge.ConnectionCount).IsEqualTo(2);
        await Assert.That(bridge.CommandCount).IsEqualTo(2);
    }

    [Test]
    public async Task AssembliesLoadedLaterExtendTheReferencesOfTheSameSession(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-reference-growth-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(projectPath, int.MaxValue);
        var compiler = new SnippetCompiler(new(NullLogger<UnityBridgeClient>.Instance));

        var first = (await compiler.GetReferencePathsAsync(projectPath, ct)).ReferenceSet!;
        await Assert.That(await compiler.FindNewReferencesAsync(projectPath, first, ct)).IsNull();

        bridge.LoadedAssemblies = [.. bridge.LoadedAssemblies, typeof(JsonNode).Assembly];
        var extended = await compiler.FindNewReferencesAsync(projectPath, first, ct);

        await Assert.That(extended!.Paths).Contains(typeof(JsonNode).Assembly.Location);
        await Assert.That(ReferenceEquals(extended.Scripts, first.Scripts)).IsTrue();
        await Assert.That(ReferenceEquals((await compiler.GetReferencePathsAsync(projectPath, ct)).ReferenceSet, extended)).IsTrue();
    }

    [Test]
    public async Task CachedCompilationReferencesRefreshMutableMetadata(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var projectPath = $"/tmp/conduit-reference-handshake-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(projectPath, int.MaxValue);
        var client = new UnityBridgeClient(NullLogger<UnityBridgeClient>.Instance);
        var compiler = new SnippetCompiler(client);

        var first = await compiler.GetReferencePathsAsync(projectPath, ct);
        await Assert.That(first.Failure).IsNull();
        await Assert.That(first.PreserveSnippets).IsFalse();
        await Broadcast(project =>
        {
            project["preserve_snippets"] = true;
            project["display_name"] = "Untrusted replacement";
        });
        var second = await compiler.GetReferencePathsAsync(projectPath, ct);
        await Assert.That(second.Failure).IsNull();
        await Assert.That(second.PreserveSnippets).IsTrue();
        await Assert.That(ReferenceEquals(first.ReferenceSet, second.ReferenceSet)).IsTrue();
        await Assert.That(client.TryGetLiveHandshake(projectPath, out var peer)).IsTrue();
        await Assert.That(peer!.DisplayName).IsEqualTo(Path.GetFileName(projectPath));
        await Broadcast(project => project["preserve_snippets"] = false);
        await Assert.That((await compiler.GetReferencePathsAsync(projectPath, ct)).PreserveSnippets).IsFalse();
        await Assert.That(bridge.ConnectionCount).IsEqualTo(1);
        await Assert.That(bridge.CommandCount).IsEqualTo(3); // one manifest and two status barriers

        async Task Broadcast(Action<JsonObject> update)
        {
            bridge.RefreshHello = update;
            var status = await client.ExecuteCommandAsync(projectPath, BridgeIdentifiers.CreateRequestId(),
                new() { CommandType = BridgeCommandTypes.Status }, TestTimeout, null, ct);
            await Assert.That(status.Result?.Outcome).IsEqualTo(ToolOutcome.Success);
        }
    }

    [Test]
    public async Task PlayerWarmReferencesUseTheMatchingLivePeer(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var root = $"/tmp/conduit-player-warm-{Guid.NewGuid():N}";
        await using var bridge = await FakeFifoBridge.StartAsync(root, int.MaxValue, endpointKind: BridgeEndpointKinds.Player);
        var target = PlayerSelector.Format(int.MaxValue);
        var client = new UnityBridgeClient(new(TimeProvider.System, () => [root]), NullLogger<UnityBridgeClient>.Instance);
        var compiler = new SnippetCompiler(client);
        var first = await compiler.GetReferencePathsAsync(target, ct);
        await Assert.That(first.Failure).IsNull();
        await Assert.That(client.TryGetLiveHandshake(target, out _)).IsFalse();
        await client.ProbeAsync(target, null, TestTimeout, ct);
        var second = await compiler.GetReferencePathsAsync(target, ct);
        await Assert.That(ReferenceEquals(first.ReferenceSet, second.ReferenceSet)).IsTrue();
        await Assert.That(bridge.ConnectionCount).IsEqualTo(2);
        await Assert.That(bridge.CommandCount).IsEqualTo(1);
    }
}
