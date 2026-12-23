#nullable enable

using System;

namespace Conduit
{
    sealed class PendingOperationState
    {
        internal string RequestID = string.Empty;
        internal string CommandType = string.Empty;
        internal BridgeCommandKind Kind;
        internal string? Target;
        internal string? Snippet;
        internal string? DisplayName;
        internal string? TestFilter;
        internal bool IncludeTestNames;
        internal string? TestRunGuid;
        internal bool RebuildCache;
        internal bool IsRestored;
        internal bool ModeChangeRequested;
        internal bool IncludeBackgroundLogs;
        internal string? BackgroundLogs;
        internal int ClientID;
        internal bool IsAcknowledged;
        internal SnippetCancellation? Cancellation;
        internal ToolLogCapture? SnippetLogs;
        // Editor time at which the client disappeared, or the snippet was asked to stop. zero if neither happened.
        internal double DetachedAt;
        internal double CancelledAt;
        // build-target and define changes reload the domain; retain the original value for the final confirmation.
        internal string? ProjectSettingPrevious;
        // session state preserves this timestamp across play-mode and compilation domain reloads.
        internal long ToolUsageStartedUtcTicks;
        internal BridgeTimings? Timings;
        internal string[] Args = Array.Empty<string>();
        internal BridgeArtifact[] Artifacts = Array.Empty<BridgeArtifact>();
        internal string[] ReimportAssetPaths = Array.Empty<string>();
    }
}
