namespace Conduit;

static class BridgeTarget
{
    /// <summary>Identifies the project or player that a caller names.</summary>
    public static string Normalize(string? value)
    {
        if (PlayerSelector.TryParse(value, out var player))
            return player.ToString();

        if (value is "player" || value?.StartsWith("player:", StringComparison.Ordinal) == true)
            throw new ArgumentException(
                $"Player selector '{value}' is malformed. Use player:<pid>; `status` on the Unity project lists the running players."
            );

        // a relative path would resolve against the server's own working directory
        return ProjectPathNormalizer.IsAbsolute(value)
            ? ProjectPathNormalizer.Normalize(value)
            : throw new ArgumentException(string.IsNullOrWhiteSpace(value)
                ? "projectPath is required."
                : $"projectPath must be absolute, but '{value}' is relative.");
    }
}
