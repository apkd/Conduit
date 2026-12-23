namespace Conduit;

static class BridgeTarget
{
    public static string Normalize(string? value)
    {
        if (PlayerSelector.TryParse(value, out var player))
            return player.ToString();

        if (value is "player" || value?.StartsWith("player:", StringComparison.Ordinal) == true)
            throw new ArgumentException(
                $"Player selector '{value}' is malformed. Use player:<pid>; `status` on the Unity project lists the running players."
            );

        return ProjectPathNormalizer.Normalize(value);
    }
}
