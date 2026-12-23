using System.Collections.Concurrent;
using System.Text.Json;

namespace Conduit;

/// <summary>Finds live player endpoints advertised through the local bridge registry.</summary>
public sealed class UnityPlayerDiscovery
{
    const int DescriptorCachePruneThreshold = 64;
    static readonly TimeSpan leaseLifetime = TimeSpan.FromSeconds(10);
    static readonly TimeSpan abandonedAfter = TimeSpan.FromHours(1);
    static readonly Lazy<string[]> defaultDiscoveryRoots = new(ConduitIpcPaths.GetDiscoveryRoots);
    internal static readonly TimeSpan ResolutionRetryDelay = TimeSpan.FromMilliseconds(25);
    readonly TimeProvider timeProvider;
    readonly Func<string[]> getDiscoveryRoots;
    readonly ConcurrentDictionary<string, CachedEndpointDescriptor> descriptorCache =
        new(StringComparer.Ordinal);

    public UnityPlayerDiscovery() : this(
        TimeProvider.System,
        static () => defaultDiscoveryRoots.Value
    ) { }

    internal UnityPlayerDiscovery(
        TimeProvider timeProvider,
        Func<string[]> getDiscoveryRoots)
    {
        this.timeProvider = timeProvider;
        this.getDiscoveryRoots = getDiscoveryRoots;
    }

    /// <summary>Lists the players that renewed their lease recently, and deletes what dead players left behind.</summary>
    internal BridgeEndpointDescriptor[] Discover()
    {
        var now = timeProvider.GetUtcNow();
        return Scan(now).Where(player => now - player.LastSeen <= leaseLifetime).Select(player => player.Endpoint).ToArray();
    }

    List<(BridgeEndpointDescriptor Endpoint, DateTimeOffset LastSeen)> Scan(DateTimeOffset now)
    {
        List<(BridgeEndpointDescriptor, DateTimeOffset)> players = [];
        foreach (var root in getDiscoveryRoots())
        {
            var endpointRoot = Path.Combine(root, "endpoints");
            if (!Directory.Exists(endpointRoot))
                continue;

            try
            {
                foreach (var endpointDirectory in Directory.EnumerateDirectories(endpointRoot))
                {
                    if (Path.GetFileName(endpointDirectory).StartsWith("editor-", StringComparison.Ordinal))
                        continue;

                    var descriptor = ReadDescriptor(endpointDirectory, out var lastSeen);
                    if (descriptor is null
                        || descriptor.EndpointKind != BridgeEndpointKinds.Player
                        || descriptor.Platform.EndsWith("Editor", StringComparison.OrdinalIgnoreCase)
                        || descriptor.ProcessId <= 0)
                        continue;

                    if (now - lastSeen > abandonedAfter && !IsRunning(descriptor, lastSeen))
                    {
                        try { Directory.Delete(endpointDirectory, recursive: true); }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } // still in use
                        continue;
                    }

                    if (descriptor.ProtocolVersion != BridgeProtocol.Version)
                        continue;
                    descriptor.EndpointDirectoryPath = endpointDirectory;
                    players.Add((descriptor, lastSeen));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // roots may disappear while Proton or another player is shutting down.
            }
        }

        if (descriptorCache.Count > DescriptorCachePruneThreshold)
            foreach (var path in descriptorCache.Keys)
                if (!File.Exists(path))
                    descriptorCache.TryRemove(path, out _);

        return players;

        // a suspended player stops renewing its lease. a process that started later merely reuses the ID.
        static bool IsRunning(BridgeEndpointDescriptor player, DateTimeOffset lastSeen)
        {
            if (!player.CanMonitorProcess)
                return false;

            using var process = ProcessInspection.TryGetProcess(player.ProcessId);
            return process != null && process.StartTime.ToUniversalTime() <= lastSeen;
        }
    }

    internal BridgeEndpointDescriptor[] FindForProject(string projectPath)
    {
        var endpoints = Discover();
        if (endpoints.Length == 0)
            return endpoints;

        var identity = UnityProjectIdentity.Read(projectPath);
        List<BridgeEndpointDescriptor>? matches = null;
        foreach (var endpoint in endpoints)
            if (identity.Matches(endpoint))
                (matches ??= []).Add(endpoint);

        return matches is null ? [] : [.. matches];
    }

    /// <summary>Whether the player's endpoint still exists. A player that is paused in a debugger does not respond, but can continue.</summary>
    internal bool IsKnown(PlayerSelector selector) =>
        Scan(timeProvider.GetUtcNow()).Any(player => player.Endpoint.ProcessId == selector.ProcessId);

    internal PlayerEndpointResolution Resolve(PlayerSelector selector)
    {
        var now = timeProvider.GetUtcNow();
        var players = Scan(now).Where(player => player.Endpoint.ProcessId == selector.ProcessId).ToArray();
        var live = players.Where(player => now - player.LastSeen <= leaseLifetime).ToArray();
        return live switch
        {
            [var player]                    => PlayerEndpointResolution.Found(player.Endpoint),
            [] when players.Length > 0      => PlayerEndpointResolution.Gone(selector, players.Max(player => player.LastSeen)),
            []                              => PlayerEndpointResolution.NotFound(selector),
            _                               => PlayerEndpointResolution.Ambiguous(selector, live.Length),
        };
    }

    internal async Task<PlayerEndpointResolution> ResolveAsync(
        PlayerSelector selector,
        CancellationToken ct)
    {
        var resolution = Resolve(selector);
        if (resolution.Endpoint is not null)
            return resolution;

        await Task.Delay(ResolutionRetryDelay, timeProvider, ct);
        return Resolve(selector);
    }

    internal async Task<BridgeEndpointDescriptor?> WaitForHandoffAsync(
        string handoffToken,
        int expectedProcessId,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var deadline = timeProvider.GetUtcNow() + timeout;
        while (timeProvider.GetUtcNow() < deadline)
        {
            foreach (var endpoint in Discover())
                if (endpoint.ProcessId == expectedProcessId
                    && string.Equals(
                        endpoint.HandoffToken,
                        handoffToken,
                        StringComparison.Ordinal
                    ))
                    return endpoint;

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeProvider, ct);
        }

        return null;
    }

    BridgeEndpointDescriptor? ReadDescriptor(
        string endpointDirectory,
        out DateTimeOffset lastSeen)
    {
        lastSeen = default;
        var path = Path.Combine(endpointDirectory, "endpoint.json");
        try
        {
            var file = new FileInfo(path);
            var length = file.Length;
            var creationTimeUtc = file.CreationTimeUtc;
            var lastWriteUtc = file.LastWriteTimeUtc;
            if (descriptorCache.TryGetValue(path, out var cached)
                && cached.Length == length
                && cached.CreationTimeUtc == creationTimeUtc
                && cached.LastWriteUtc == lastWriteUtc)
            {
                lastSeen = cached.LastSeenUtc;
                return cached.Descriptor;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var descriptor = JsonSerializer.Deserialize(stream, ConduitJsonContext.Default.BridgeEndpointDescriptor);
            if (descriptor is null || !TryReadTimestamp(descriptor.LastSeenUtc, out lastSeen))
                return null;

            file.Refresh();
            if (file.Exists
                && file.Length == length
                && file.CreationTimeUtc == creationTimeUtc
                && file.LastWriteTimeUtc == lastWriteUtc)
                descriptorCache[path] = new(
                    length,
                    creationTimeUtc,
                    lastWriteUtc,
                    lastSeen,
                    descriptor
                );

            return descriptor;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // under Wine, the file is missing for a moment whenever the player renews its lease.
            if (!descriptorCache.TryGetValue(path, out var lastRead))
                return null;

            lastSeen = lastRead.LastSeenUtc;
            return lastRead.Descriptor;
        }
    }

    static bool TryReadTimestamp(string value, out DateTimeOffset timestamp) =>
        DateTimeOffset.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind,
            out timestamp
        );

    readonly record struct CachedEndpointDescriptor(
        long Length,
        DateTime CreationTimeUtc,
        DateTime LastWriteUtc,
        DateTimeOffset LastSeenUtc,
        BridgeEndpointDescriptor Descriptor
    );
}
