namespace Conduit;

sealed class CachedConnectionEntry
{
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    // Lock-free probes must observe the connection and its identity as one snapshot.
    internal volatile BridgeClientConnection? Connection;

    internal bool TryGetActive(out BridgeClientConnection? connection, out BridgeProjectHandshake? handshake)
    {
        connection = Connection;
        handshake = connection?.Handshake;
        return connection is { CanTakeRequest: true };
    }

    internal async Task DisposeConnectionAsync(BridgeClientConnection? expectedConnection = null)
    {
        var connection = Connection;
        if (connection is null || expectedConnection is not null && !ReferenceEquals(connection, expectedConnection))
            return;

        Connection = null;
        await connection.DisposeAsync();
    }
}
