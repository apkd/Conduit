using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Conduit;

public sealed partial class UnityBridgeClient : IAsyncDisposable
{
    static readonly TimeSpan connectAttemptTimeout = TimeSpan.FromMilliseconds(750);
    static readonly TimeSpan initialConnectWindow = TimeSpan.FromSeconds(15);
    static readonly TimeSpan connectRetryDelay = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan commandCancellationSendTimeout = TimeSpan.FromSeconds(2);
    readonly ConcurrentDictionary<string, CachedConnectionEntry> connectionCache = new(ProjectPathComparer.Instance);
    readonly UnityPlayerDiscovery playerDiscovery;
    readonly ILogger<UnityBridgeClient> logger;

    public UnityBridgeClient(ILogger<UnityBridgeClient> logger)
        : this(new(), logger) { }

    public UnityBridgeClient(UnityPlayerDiscovery playerDiscovery, ILogger<UnityBridgeClient> logger)
    {
        this.playerDiscovery = playerDiscovery;
        this.logger = logger;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var entry in connectionCache.Values)
            await entry.DisposeConnectionAsync();
    }

    internal Task<BridgeClientResult> ProbeAsync(string projectPath, int? processIdHint, CancellationToken ct)
        => ProbeAsync(projectPath, processIdHint, initialConnectWindow, ct);

    internal async Task<BridgeClientResult> ProbeAsync(string projectPath, int? processIdHint, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var normalizedProjectPath = BridgeTarget.Normalize(projectPath);
        var cacheEntry = connectionCache.GetOrAdd(normalizedProjectPath, static _ => new());
        var gateAcquired = false;

        try
        {
            await cacheEntry.Gate.WaitAsync(timeoutCts.Token);
            gateAcquired = true;
            if (cacheEntry.TryGetActive(out _, out var cachedHandshake))
                return BridgeClientResult.Connected(cachedHandshake!);
            await cacheEntry.DisposeConnectionAsync();

            var connectResult = await TryConnectUntilReadyAsync(
                normalizedProjectPath,
                DateTimeOffset.UtcNow + timeout,
                timeoutCts.Token,
                ct
            );

            if (connectResult.Connection is { } connection && connectResult.Result.Handshake is { } handshake)
            {
                cacheEntry.Connection = connection;
                return BridgeClientResult.Connected(handshake);
            }

            return connectResult.Result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return BridgeClientResult.Failure(
                handshake: null,
                BridgeRuntimeFailureKind.ConnectTimedOut,
                $"Could not establish a Unity connection for '{normalizedProjectPath}' in time.",
                commandSent: false
            );
        }
        finally
        {
            if (gateAcquired)
                cacheEntry.Gate.Release();
        }
    }

    internal async Task<BridgeClientResult> ExecuteCommandAsync(
        string projectPath,
        string requestId,
        BridgeCommand command,
        TimeSpan timeout,
        int? processIdHint,
        CancellationToken ct,
        CancellationToken commandCancellation = default,
        bool waitForCompletion = false,
        TaskCompletionSource? admitted = null,
        bool resumeOnly = false,
        string? expectedSessionId = null,
        int? expectedProcessId = null,
        Action<string>? onCompilationErrors = null,
        OperationTiming? timing = null
    )
    {
        var normalizedProjectPath = BridgeTarget.Normalize(projectPath);
        if (PlayerSelector.TryParse(normalizedProjectPath, out _)
            && command.CommandType is BridgeCommandTypes.CompilationReferences or BridgeCommandTypes.AssemblyBlob)
        {
            var fresh = await ConnectAsync();
            if (fresh.Connection is not { } isolated || fresh.Result.Handshake is not { } player)
                return fresh.Result;
            await using (isolated)
                return await ExecuteAsync(isolated, player);
        }

        var cacheEntry = connectionCache.GetOrAdd(normalizedProjectPath, static _ => new());
        BridgeClientConnection connection;
        BridgeProjectHandshake handshake;

        await cacheEntry.Gate.WaitAsync(ct);
        try
        {
            if (!cacheEntry.TryGetActive(out var activeConnection, out var activeHandshake))
            {
                using var connect = timing?.Measure(resumeOnly ? "reconnect" : "connect");
                if (timing is { Category: "other" })
                    timing.Category = "cold";
                await cacheEntry.DisposeConnectionAsync();

                var connectResult = await ConnectAsync();

                if (connectResult.Connection is not { } newConnection || connectResult.Result.Handshake is not { } newHandshake)
                    return connectResult.Result;

                cacheEntry.Connection = newConnection;
                activeConnection = newConnection;
                activeHandshake = newHandshake;
            }

            connection = activeConnection!;
            handshake = activeHandshake!;
        }
        finally
        {
            cacheEntry.Gate.Release();
        }

        if (!resumeOnly && expectedSessionId is not null && expectedSessionId != handshake.SessionInstanceId)
            return BridgeClientResult.Failure(
                handshake, BridgeRuntimeFailureKind.SessionChanged,
                "Unity reloaded after compilation, before the command could be sent.", commandSent: false);

        // a command that is repeated after a lost connection belongs to the Editor that received it first
        if (expectedProcessId is { } expected && expected != handshake.EditorProcessId)
            return BridgeClientResult.Failure(
                handshake, BridgeRuntimeFailureKind.ProcessExited, $"Unity editor process {expected} was replaced.", commandSent: false);

        if (timing != null)
        {
            command.IncludeTimings = true;
            if (timing.Category == "other")
                timing.Category = "warm";
        }
        var result = await ExecuteAsync(connection, handshake);
        timing?.IncludeUnity(result.Result?.UnityTimings);

        // A request deadline says nothing about other requests on the multiplexed connection.
        if (!connection.IsConnected || result.FailureKind == BridgeRuntimeFailureKind.ProcessExited)
        {
            await cacheEntry.Gate.WaitAsync(CancellationToken.None);
            try
            {
                await cacheEntry.DisposeConnectionAsync(connection);
            }
            finally
            {
                cacheEntry.Gate.Release();
            }
        }

        return result;

        Task<BridgeClientResult> ExecuteAsync(BridgeClientConnection peer, BridgeProjectHandshake identity)
            => WaitForCommandResultAsync(peer, identity, requestId, command.CommandType, timeout, command,
                commandCancellation, ct, waitForCompletion, admitted, resumeOnly, onCompilationErrors, timing);

        async Task<(BridgeClientConnection? Connection, BridgeClientResult Result)> ConnectAsync()
        {
            var window = timeout < initialConnectWindow ? timeout : initialConnectWindow;
            using var initial = CancellationTokenSource.CreateLinkedTokenSource(ct);
            initial.CancelAfter(window);
            return await TryConnectUntilReadyAsync(normalizedProjectPath, DateTimeOffset.UtcNow + window, initial.Token, ct);
        }
    }

    internal bool TryGetLiveHandshake(string projectPath, out BridgeProjectHandshake? handshake)
    {
        var normalizedProjectPath = BridgeTarget.Normalize(projectPath);
        if (!connectionCache.TryGetValue(normalizedProjectPath, out var cacheEntry))
        {
            handshake = null;
            return false;
        }

        return cacheEntry.TryGetActive(out _, out handshake);
    }

    internal bool IsPlayerLive(PlayerSelector player) => playerDiscovery.Resolve(player).Endpoint is not null;
}
