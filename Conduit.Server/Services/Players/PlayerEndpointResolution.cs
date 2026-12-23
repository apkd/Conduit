namespace Conduit;

readonly record struct PlayerEndpointResolution(
    BridgeEndpointDescriptor? Endpoint,
    string? Diagnostic
)
{
    public static PlayerEndpointResolution Found(BridgeEndpointDescriptor endpoint) =>
        new(endpoint, null);

    public static PlayerEndpointResolution NotFound(PlayerSelector selector) =>
        new(null, $"No live Unity player uses selector '{selector}'.");

    public static PlayerEndpointResolution Gone(PlayerSelector selector, DateTimeOffset lastSeen) =>
        new(null, $"Unity player {selector.ProcessId} is no longer running. It was last seen at {lastSeen.ToLocalTime():yyyy-MM-dd HH:mm:ss}.");

    public static PlayerEndpointResolution Ambiguous(
        PlayerSelector selector,
        int endpointCount
    ) =>
        new(
            null,
            $"Player selector '{selector}' is ambiguous: {endpointCount} live player sessions use that process ID."
        );
}
