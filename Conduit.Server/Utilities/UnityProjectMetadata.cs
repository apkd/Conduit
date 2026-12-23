using System.Text.RegularExpressions;

namespace Conduit;

static class UnityProjectMetadata
{
    /// <summary>Reads the Unity Editor version from a project's ProjectVersion.txt file.</summary>
    internal static string? TryReadEditorVersion(string projectVersionPath)
    {
        try
        {
            foreach (var line in File.ReadLines(projectVersionPath))
            {
                const string prefix = "m_EditorVersion:";
                var lineSpan = line.AsSpan();
                if (!lineSpan.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                var version = lineSpan[prefix.Length..].Trim();
                return version.IsEmpty ? null : version.ToString();
            }
        }
        catch { }

        return null;
    }

    /// <summary>Extracts a Unity project path from an editor command line. A relative path needs the Editor's working directory.</summary>
    internal static string? TryExtractProjectPathFromCommandLine(
        string? commandLine,
        Regex projectPathArgumentPattern,
        Func<string?> getWorkingDirectory
    )
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return null;

        var match = projectPathArgumentPattern.Match(commandLine);
        if (!match.Success)
            return null;

        var projectPath = match.Groups["path"].Value;
        if (string.IsNullOrWhiteSpace(projectPath))
            return null;

        if (!ProjectPathNormalizer.IsAbsolute(projectPath))
        {
            if (getWorkingDirectory() is not { } workingDirectory)
                return null;
            // Unity makes the project its working directory while it starts
            var path = Path.Combine(workingDirectory, projectPath);
            projectPath = Directory.Exists(path) ? path : workingDirectory;
        }
        return ProjectPathNormalizer.Normalize(projectPath);
    }
}
