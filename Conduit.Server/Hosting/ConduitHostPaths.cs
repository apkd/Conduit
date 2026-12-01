namespace Conduit;

static class ConduitHostPaths
{
    internal static string GetServerLogPath(string? configuredPath)
        => configuredPath == null
            ? Path.Combine(Path.GetTempPath(), "Conduit", "conduit-mcp-server.log")
            : Path.GetFullPath(configuredPath);
}
