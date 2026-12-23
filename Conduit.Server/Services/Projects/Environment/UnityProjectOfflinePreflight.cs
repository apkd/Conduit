namespace Conduit;

static class UnityProjectOfflinePreflight
{
    public const string InvalidProjectDiagnostic
        = "The specified path is not a valid Unity project.";

    public const string OfflineDiagnostic
        = "No Unity editor process is running for this project. Use 'restart' to bring it online.";

    public const string MissingPackageDiagnostic =
        "The target Unity project does not have the Conduit package installed.\n"
        + "The manifest.json file should contain:\n\n"
        + "\"dependencies\": {\n"
        + "  \"dev.tryfinally.conduit\": \"https://github.com/apkd/Conduit.git?path=/Conduit.Unity#release\",";

    public const string UnresponsiveBridgeDiagnostic
        = "A Unity editor process is running for this project, but the Unity connection is not responding.";

    public static async Task<OfflinePreflightResult> ExecuteAsync(
        string normalizedProjectPath,
        UnityProjectEnvironmentInspector environmentInspector,
        UnityProjectRegistry projectRegistry,
        UnityBridgeClient bridgeClient,
        TimeSpan noProcessTimeout,
        CancellationToken ct
    )
    {
        var snapshot = environmentInspector.Inspect(normalizedProjectPath);
        if (!snapshot.IsUnityProject)
        {
            projectRegistry.MarkReachable(normalizedProjectPath, false);
            return new(snapshot, null, true, InvalidProjectDiagnostic);
        }

        if (snapshot.WasClosedAfterIdle)
        {
            projectRegistry.MarkReachable(normalizedProjectPath, false);
            return new(snapshot, null, true, BridgeIdleCloseMarker.Diagnostic);
        }

        var timeout = snapshot.MatchedProcess is null ? noProcessTimeout : UnityToolTimeouts.StatusCommand;

        var probeExecution = await bridgeClient.ProbeAsync(
            normalizedProjectPath,
            snapshot.MatchedProcess?.ProcessId,
            timeout,
            ct
        );

        if (probeExecution.Handshake is not null || probeExecution.Result is not null)
            return new(snapshot, probeExecution, false, string.Empty);

        var blockedDiagnostic = ResolveBlockedDiagnostic(
            snapshot,
            probeExecution,
            snapshot.MatchedProcess is null ? null : environmentInspector.TryReadSafeModeDiagnostic(snapshot),
            environmentInspector.HasConduitPackageSignal(normalizedProjectPath)
        );

        if (string.IsNullOrWhiteSpace(blockedDiagnostic))
            return new(snapshot, null, false, string.Empty);

        projectRegistry.MarkReachable(normalizedProjectPath, false);
        return new(snapshot, probeExecution, true, blockedDiagnostic);
    }

    internal static string? ResolveBlockedDiagnostic(
        UnityProjectEnvironmentInspector environmentInspector,
        string normalizedProjectPath,
        BridgeClientResult probeExecution,
        UnityProjectEnvironmentSnapshot? snapshot = null
    )
    {
        var currentSnapshot = snapshot ?? environmentInspector.Inspect(normalizedProjectPath);
        return ResolveBlockedDiagnostic(
            currentSnapshot,
            probeExecution,
            currentSnapshot.MatchedProcess is null ? null : environmentInspector.TryReadSafeModeDiagnostic(currentSnapshot),
            environmentInspector.HasConduitPackageSignal(normalizedProjectPath)
        );
    }

    internal static string? ResolveBlockedDiagnostic(
        UnityProjectEnvironmentSnapshot snapshot,
        BridgeClientResult probeExecution,
        string? safeModeDiagnostic,
        bool hasConduitPackageSignal
    )
    {
        if (!snapshot.IsUnityProject)
            return InvalidProjectDiagnostic;

        if (snapshot.WasClosedAfterIdle)
            return BridgeIdleCloseMarker.Diagnostic;

        if (!string.IsNullOrWhiteSpace(safeModeDiagnostic))
            return safeModeDiagnostic;

        if (probeExecution.FailureKind is BridgeRuntimeFailureKind.InvalidHandshake
            or BridgeRuntimeFailureKind.ProtocolMismatch
            or BridgeRuntimeFailureKind.ProjectMismatch
            or BridgeRuntimeFailureKind.HandshakeDisconnected
            or BridgeRuntimeFailureKind.ProcessExited)
            return probeExecution.FailureDiagnostic;

        if (!hasConduitPackageSignal)
            return MissingPackageDiagnostic;

        if (snapshot.MatchedProcess is null)
            return OfflineDiagnostic + DescribeRealPath(snapshot.ProjectPath);

        return UnresponsiveBridgeDiagnostic;
    }

    // Unity can have opened the project through its real path, which is a different project for Conduit
    static string? DescribeRealPath(string projectPath)
        => ProjectPathNormalizer.TryResolveLinks(projectPath) is { } realPath && realPath != projectPath
            ? $" The path contains a symbolic link. Its real path is {realPath}. Use that one if Unity opened the project there."
            : null;
}
