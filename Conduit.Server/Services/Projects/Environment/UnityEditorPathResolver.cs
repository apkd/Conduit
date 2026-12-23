using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Conduit;

static partial class UnityEditorPathResolver
{
    [GeneratedRegex(@"(?<=[/\\])\d+\.\d+\.\d+[abfp]\d+(?=[/\\])", RegexOptions.CultureInvariant)]
    private static partial Regex VersionDirectoryRegex();

    internal static bool TryResolve(
        UnityProjectEnvironmentSnapshot snapshot, Process? process,
        [NotNullWhen(true)] out string? path, [NotNullWhen(false)] out string? diagnostic)
    {
        var processPath = ProcessInspection.TryGetProcessPath(process) ?? snapshot.MatchedProcess?.ExecutablePath;
        path = ResolveUnityEditorPath(
            snapshot.EditorVersion,
            processPath,
            Environment.GetEnvironmentVariable("CONDUIT_UNITY_EDITOR"),
            Environment.GetEnvironmentVariable("UNITY_EDITOR"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            OperatingSystem.IsWindows(),
            OperatingSystem.IsLinux(),
            File.Exists
        );
        diagnostic = path != null ? null
            : IsOtherVersion(processPath, snapshot.EditorVersion)
                ? $"This project is set to Unity {snapshot.EditorVersion}, which is not installed. The running Editor is {VersionDirectoryRegex().Match(processPath!).Value}. "
                  + "That version would have to convert the project first. "
                  + "Install the project's version, or set `CONDUIT_UNITY_EDITOR` to the path of the Editor to use."
                : "Could not find a Unity Editor for this project. Set `CONDUIT_UNITY_EDITOR` to its path.";
        return path != null;
    }

    // a pull can change the project version while an older Editor is running
    static bool IsOtherVersion([NotNullWhen(true)] string? processPath, string? editorVersion)
        => editorVersion is { Length: > 0 }
           && VersionDirectoryRegex().Match(processPath ?? "") is { Success: true } match
           && match.Value != editorVersion;

    internal static bool HasVersion(string editorPath, string? editorVersion)
        => VersionDirectoryRegex().Match(editorPath) is { Success: true } match && match.Value == editorVersion;

    internal static string? ResolveUnityEditorPath(
        string? editorVersion,
        string? processPath,
        string? conduitEditorOverride,
        string? unityEditorOverride,
        string userHome,
        string programFiles,
        bool isWindows,
        bool isLinux,
        Func<string, bool> fileExists
    )
    {
        foreach (var candidate in EnumerateUnityEditorPathCandidates(
                     editorVersion,
                     processPath,
                     conduitEditorOverride,
                     unityEditorOverride,
                     userHome,
                     programFiles,
                     isWindows,
                     isLinux
                 ))
            if (!string.IsNullOrWhiteSpace(candidate) && fileExists(candidate))
                return candidate;

        return null;
    }

    static IEnumerable<string> EnumerateUnityEditorPathCandidates(
        string? editorVersion,
        string? processPath,
        string? conduitEditorOverride,
        string? unityEditorOverride,
        string userHome,
        string programFiles,
        bool isWindows,
        bool isLinux
    )
    {
        var otherVersion = IsOtherVersion(processPath, editorVersion);
        if (!string.IsNullOrWhiteSpace(processPath) && !otherVersion)
            yield return processPath;

        if (!string.IsNullOrWhiteSpace(conduitEditorOverride))
            yield return conduitEditorOverride;

        if (!string.IsNullOrWhiteSpace(unityEditorOverride))
            yield return unityEditorOverride;

        if (string.IsNullOrWhiteSpace(editorVersion))
            yield break;

        if (otherVersion)
            yield return VersionDirectoryRegex().Replace(processPath!, editorVersion);

        if (isWindows && !string.IsNullOrWhiteSpace(programFiles))
        {
            yield return Path.Combine(programFiles, "Unity", "Hub", "Editor", editorVersion, "Editor", "Unity.exe");
            yield return Path.Combine(programFiles, "Unity", "Editor", "Unity.exe");
        }

        if (!isLinux)
            yield break;

        yield return Path.Combine("/opt", "unity", editorVersion, "Editor", "Unity");
        yield return Path.Combine("/opt", "Unity", "Hub", "Editor", editorVersion, "Editor", "Unity");

        if (string.IsNullOrWhiteSpace(userHome))
            yield break;

        yield return Path.Combine(userHome, "Unity", "Hub", "Editor", editorVersion, "Editor", "Unity");
        yield return Path.Combine(userHome, ".local", "share", "Unity", "Hub", "Editor", editorVersion, "Editor", "Unity");
    }
}
