using System.IO.Enumeration;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Conduit;

/// <summary>An empty lookup is misleading if the script that it asks for exists, but Unity did not compile it yet.</summary>
static partial class UncompiledScripts
{
    [GeneratedRegex(@"\bNo [\w ]+ match(ed|es)\b|\berror CS(0103|0117|0234|0246|1061)\b")]
    private static partial Regex FailedLookup { get; }

    internal static string? Explain(string projectPath, BridgeCommandKind kind, ToolExecutionResult result, DateTimeOffset loadedUtc)
    {
        var text = kind switch
        {
            BridgeCommandKind.Reflect => result.ReturnValue,
            BridgeCommandKind.ExecuteCode or BridgeCommandKind.Detour or BridgeCommandKind.ViewIl
                or BridgeCommandKind.RunTestsEditMode or BridgeCommandKind.RunTestsPlayMode or BridgeCommandKind.RunTestsPlayer
                => $"{result.Diagnostic}\n{result.Exception?.Message}",
            _ => null,
        };
        return text != null && loadedUtc != default && FailedLookup.IsMatch(text) && FindNewest(projectPath, loadedUtc) is { } script
            ? $"Unity did not compile the newest scripts yet, for example {script}. Call unity.refresh_asset_database, then try again."
            : null;
    }

    /// <summary>Finds the last script that changed after Unity loaded the project's assemblies.</summary>
    internal static string? FindNewest(string projectPath, DateTimeOffset loadedUtc)
    {
        var root = ProjectPathNormalizer.ToPlatformPath(projectPath);
        var packages = Path.Combine(root, "Packages");
        var newest = ReadLocalPackages(packages)
            .Append(packages)
            .Append(Path.Combine(root, "Assets"))
            .Where(Directory.Exists)
            .SelectMany(EnumerateScripts)
            .Where(script => script.ChangedUtc > loadedUtc)
            .OrderByDescending(script => script.ChangedUtc)
            .FirstOrDefault();
        return newest.Path is { } path ? Path.GetRelativePath(root, path).Replace('\\', '/') : null;
    }

    static FileSystemEnumerable<(string Path, DateTimeOffset ChangedUtc)> EnumerateScripts(string directory) =>
        new(directory, (ref entry) => (entry.ToFullPath(), entry.LastWriteTimeUtc),
            // the default options skip hidden folders, as Unity does
            new() { RecurseSubdirectories = true, MaxRecursionDepth = 64 })
        {
            ShouldIncludePredicate = (ref entry) => !entry.IsDirectory && Path.GetExtension(entry.FileName) is ".cs" or ".asmdef" or ".asmref",
            // the leading dot hides a folder only on Unix
            ShouldRecursePredicate = (ref entry) => !entry.FileName.EndsWith('~') && !entry.FileName.StartsWith('.'),
        };

    static IEnumerable<string> ReadLocalPackages(string packages)
    {
        const string prefix = "file:";
        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(packages, "manifest.json")));
            return manifest.RootElement.TryGetProperty("dependencies", out var dependencies)
                ? dependencies.EnumerateObject()
                    .Select(dependency => dependency.Value.GetString())
                    .Where(version => version?.StartsWith(prefix, StringComparison.Ordinal) == true)
                    .Select(version => Path.GetFullPath(version![prefix.Length..], packages))
                    .ToArray()
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return [];
        }
    }
}
