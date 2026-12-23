#nullable enable

namespace Conduit
{
    /// <summary>Defines the bridge wire version shared by the server, Editor, and player.</summary>
    static class BridgeContract
    {
        public const int Version = 10;

        /// <summary>Ends a diagnostic that the server completes with the errors in the Editor log.</summary>
        public const string CompileErrorEnding = "project has compilation errors.";

        /// <summary>Asks `status` to list edited assets, which needs a scan of every loaded object.</summary>
        public const string UnsavedAssetsArgument = "unsaved_assets";

        public static string FormatProtocolMismatch(int serverVersion, int unityVersion)
            => serverVersion < unityVersion
                ? $"Conduit server protocol {serverVersion} is older than Unity Editor bridge protocol {unityVersion}."
                : $"Unity Editor bridge protocol {unityVersion} is older than Conduit server protocol {serverVersion}.";
    }
}
