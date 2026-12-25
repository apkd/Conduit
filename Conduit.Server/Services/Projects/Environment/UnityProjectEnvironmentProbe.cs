namespace Conduit;

static class UnityProjectEnvironmentProbe
{
    internal const string SafeModeDiagnostic = "The Unity Editor is in Safe Mode.";
    internal const string RefreshAssetDatabaseSafeModeDiagnostic =
        "The Unity Editor is in Safe Mode. To compile the scripts again, call `restart`.";
    internal const string TermsDiagnostic =
        $"Unity shows the \"{UnityWindowTitleClassifier.TermsTitle}\" window. Ask the user to answer it.";

    internal static UnityProjectEnvironmentSnapshot Inspect(string projectPath)
    {
        var normalizedProjectPath = ProjectPathNormalizer.Normalize(projectPath);
        var platformProjectPath = ProjectPathNormalizer.ToPlatformPath(normalizedProjectPath);
        var projectVersionPath = Path.Combine(platformProjectPath, "ProjectSettings", "ProjectVersion.txt");
        var editorVersion = UnityProjectMetadata.TryReadEditorVersion(projectVersionPath);
        var runningUnityProcesses = UnityEditorProcessProbe.QueryUnityProcesses();
        return new(
            normalizedProjectPath,
            editorVersion != null || File.Exists(projectVersionPath),
            editorVersion,
            UnityProjectPackageProbe.InspectLockfile(Path.Combine(platformProjectPath, "Temp", "UnityLockfile")),
            runningUnityProcesses.Count(process => !UnityEditorProcessProbe.IsAuxiliary(process)),
            UnityEditorProcessProbe.FindMatchingProjectProcess(runningUnityProcesses, normalizedProjectPath)
        ) { HasIdleCloseMarker = BridgeIdleCloseMarker.Exists(platformProjectPath) };
    }
}
