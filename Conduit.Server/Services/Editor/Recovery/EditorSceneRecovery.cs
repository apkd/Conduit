using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Conduit;

/// <summary>Brings back the user's scenes when the next Editor starts.</summary>
static class EditorSceneRecovery
{
    internal static void Run(string projectPath, StringBuilder report)
    {
        projectPath = ProjectPathNormalizer.ToPlatformPath(projectPath);
        var scenes = ReadOpenScenes(projectPath);
        ReopenScenes(projectPath, scenes);
        PreserveBackups(projectPath, scenes, report);
    }

    static OpenScene[] ReadOpenScenes(string projectPath)
    {
        try
        {
            using var stream = File.OpenRead(OpenSceneRecord.GetPath(projectPath));
            return JsonSerializer.Deserialize(stream, ConduitJsonContext.Default.OpenSceneRecord)?.Scenes ?? [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>Corrects the file Unity reads at startup, which can still name a scene from a test run.</summary>
    static void ReopenScenes(string projectPath, OpenScene[] scenes)
    {
        var known = scenes
            .Where(scene => scene.Path.StartsWith("Packages/", StringComparison.Ordinal)
                            || scene.Path.Length > 0 && File.Exists(Path.Combine(projectPath, scene.Path)))
            .ToArray();
        if (!known.Any(scene => scene is { IsLoaded: true, IsActive: true }))
            return;

        var setup = new StringBuilder("sceneSetups:\n");
        foreach (var scene in known)
            setup.Append(CultureInfo.InvariantCulture, $"""
                - path: '{scene.Path.Replace("'", "''")}'
                  isLoaded: {(scene.IsLoaded ? 1 : 0)}
                  isActive: {(scene.IsActive ? 1 : 0)}
                  isSubScene: {(scene.IsSubScene ? 1 : 0)}

                """);
        try { File.WriteAllText(Path.Combine(projectPath, "Library", "LastSceneManagerSetup.txt"), setup.ToString().ReplaceLineEndings("\n")); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Copies the backups Unity made when Play Mode began, unless they match what is already saved.</summary>
    static void PreserveBackups(string projectPath, OpenScene[] scenes, StringBuilder report)
    {
        var directory = Path.Combine(projectPath, "Temp", "__Backupscenes");
        if (!Directory.Exists(directory))
            return;

        // unity numbers the backups in the order of the loaded scenes
        var backups = Directory.GetFiles(directory, "*.backup")
            .OrderBy(path => int.TryParse(Path.GetFileNameWithoutExtension(path), out var index) ? index : int.MaxValue)
            .ToArray();
        var loaded = Array.FindAll(scenes, scene => scene.IsLoaded);
        foreach (var (index, backup) in backups.Index())
        {
            var scene = loaded.Length == backups.Length ? loaded[index] : null;
            if (scene is not { IsDirty: false })
            {
                var name = scene?.Path is { Length: > 0 } path ? Path.GetFileNameWithoutExtension(path) : "Untitled";
                var copy = CopyToRecovery(projectPath, backup, name);
                report.AppendLine(scene?.Path is { Length: > 0 } source
                    ? $"Saved the unsaved changes to `{source}` as `{copy}`."
                    : $"Saved an unsaved scene as `{copy}`.");
            }
        }
        // unity offers to recover these backups in a dialog that blocks startup, even if the folder is empty
        Directory.Delete(directory, recursive: true);
    }

    static string CopyToRecovery(string projectPath, string backup, string name)
    {
        Directory.CreateDirectory(Path.Combine(projectPath, "Assets", "_Recovery"));
        var stem = string.Create(CultureInfo.InvariantCulture, $"Assets/_Recovery/{name} (unsaved {File.GetLastWriteTime(backup):yyyy-MM-dd HH-mm})");
        var copy = stem + ".unity";
        for (var suffix = 2; File.Exists(Path.Combine(projectPath, copy)); suffix++)
            copy = $"{stem} {suffix}.unity";
        File.Copy(backup, Path.Combine(projectPath, copy));
        return copy;
    }
}
