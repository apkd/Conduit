#nullable enable

namespace Conduit
{
    /// <summary>Defines the bridge wire version shared by the server, Editor, and player.</summary>
    static class BridgeContract
    {
        public const int Version = 10;

        /// <summary>The Editor closes a connection that sends nothing for this long, so the server replaces it a little earlier.</summary>
        public const int IdleCloseSeconds = 30;

        /// <summary>Ends a diagnostic that the server completes with the errors in the Editor log.</summary>
        public const string CompileErrorEnding = "project has compilation errors.";

        /// <summary>Tells the server that a queued command had no effect, so it can send the command again.</summary>
        public const string NotStartedDiagnostic = "Unity reloaded its scripts before this command started. It did not run.";

        /// <summary>Answers a request to resume a command that Unity doesn't know.</summary>
        public const string UnknownRequestDiagnostic =
            "The result of the original request is no longer available. Some of its changes may have happened. It was not run again.";

        /// <summary>Asks `status` to list edited assets, which needs a scan of every loaded object.</summary>
        public const string UnsavedAssetsArgument = "unsaved_assets";

        public static string FormatProtocolMismatch(int serverVersion, int unityVersion)
            => serverVersion < unityVersion
                ? $"The MCP server (protocol {serverVersion}) is older than the MCP package in Unity (protocol {unityVersion})."
                : $"The MCP package in Unity (protocol {unityVersion}) is older than the MCP server (protocol {serverVersion}).";
    }
}
