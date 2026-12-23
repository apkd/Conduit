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
                $"`{value}` is not a valid player. Use `player:<pid>`. Call `status` with the project path to list its running players."
            );

        // a relative path would resolve against the server's own working directory
        return ProjectPathNormalizer.IsAbsolute(value)
            ? ProjectPathNormalizer.Normalize(value)
            : throw new ArgumentException(string.IsNullOrWhiteSpace(value)
                ? "`projectPath` is required."
                : $"`projectPath` must be absolute, but `{value}` is relative.");
    }
}
