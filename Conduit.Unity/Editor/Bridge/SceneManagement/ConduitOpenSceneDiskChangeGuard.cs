#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace Conduit
{
    /// <summary>
    /// Loads open scenes again when their files change on disk. When Unity imports a scene that is loaded, it asks
    /// whether to reload it in a modal prompt, which would stop Conduit. The scene is therefore unloaded during its import.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class ConduitOpenSceneDiskChangeGuard
    {
        const double SettleSeconds = 0.5;

        static readonly DateTime domainLoadTime = DateTime.UtcNow;
        // the version of each file that Unity has imported
        static readonly Dictionary<string, FileVersion> imported = new(StringComparer.OrdinalIgnoreCase);
        // a writer may still be busy with a file, so a change waits until it is stable. it is handled only once.
        static readonly Dictionary<string, (FileVersion Version, double Since, bool Handled)> changes = new(StringComparer.OrdinalIgnoreCase);
        static double nextCheck;

        internal static void Initialize()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            foreach (var scene in GetLoadedScenes())
                RememberImported(scene.path);
            if (PrefabStageUtility.GetCurrentPrefabStage() is { } stage)
                RememberImported(stage.assetPath);
            PrefabStage.prefabStageOpened += static stage => RememberImported(stage.assetPath);
            EditorPump.Update += OnEditorUpdate;
        }

        /// <summary>
        /// Runs an import of files that may belong to open scenes. Returns why it cannot run, or null.
        /// Unity also prompts for unchanged files if they are in <paramref name="reimportedPaths"/>.
        /// Without an <paramref name="import"/>, only the changed scenes are imported.
        /// </summary>
        internal static string? TryImport(string commandType, string[] reimportedPaths, Action? import)
        {
            var scenes = GetLoadedScenes().Where(scene => IsImported(scene.path)).ToArray();
            var stage = ConduitSceneCommandUtility.GetDirtyPrefabStage();
            if (GetUnsaved(scenes, stage != null && IsImported(stage.assetPath)) is { Length: > 0 } unsaved)
                return BuildUnsavedDiagnostic($"Cannot run `{commandType}`", unsaved);

            ImportWhileUnloaded(scenes, import);
            return null;

            bool IsImported(string path) => reimportedPaths.Contains(path) || IsUnimported(path, out _);
        }

        static void OnEditorUpdate()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now < nextCheck || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating
                || PrefabStageUtility.GetCurrentPrefabStage() != null) // loading a scene would close it
                return;

            nextCheck = now + SettleSeconds;
            CheckForSceneChanges(now);
        }

        internal static void CheckForSceneChanges(double now)
        {
            using var pooled = ConduitPool.GetPooledList<Scene>(out var changed);
            foreach (var scene in GetLoadedScenes())
            {
                if (!IsUnimported(scene.path, out var version))
                    changes.Remove(scene.path);
                else if (!changes.TryGetValue(scene.path, out var change) || !change.Version.Equals(version))
                    changes[scene.path] = (version, now, false);
                else if (!change.Handled && now - change.Since >= SettleSeconds)
                {
                    changes[scene.path] = (version, change.Since, true);
                    changed.Add(scene);
                }
            }
            if (changed.Count == 0)
                return;

            if (GetUnsaved(changed, stageChanged: false) is { Length: > 0 } unsaved)
                ConduitDiagnostics.Warn(BuildUnsavedDiagnostic("Open scenes were not reloaded", unsaved));

            ImportWhileUnloaded(changed.Where(static scene => !scene.isDirty).ToArray(), import: null);
        }

        static void ImportWhileUnloaded(IReadOnlyCollection<Scene> scenes, Action? import)
        {
            if (scenes.Count == 0)
            {
                import?.Invoke();
                return;
            }

            var paths = scenes.Select(scene => scene.path).ToArray();
            ConduitDiagnostics.Info($"Reloading open scenes from their files:\n- {string.Join("\n- ", paths)}");
            ConduitSceneCommandUtility.ReloadScenes(paths, import ?? (() => Array.ForEach(paths, AssetDatabase.ImportAsset)));
        }

        // loading a scene also leaves Prefab Mode, which prompts if the prefab has unsaved changes
        static string[] GetUnsaved(IReadOnlyCollection<Scene> changedScenes, bool stageChanged)
        {
            var unsaved = changedScenes.Where(static scene => scene.isDirty).Select(static scene => scene.path);
            if ((stageChanged || changedScenes.Count > 0) && ConduitSceneCommandUtility.GetDirtyPrefabStage() is { } stage)
                unsaved = unsaved.Append(ConduitSceneCommandUtility.Describe(stage));
            return unsaved.ToArray();
        }

        static string BuildUnsavedDiagnostic(string failure, string[] unsaved)
            => $"{failure}, because loading the files from disk would lose unsaved changes:\n- {string.Join("\n- ", unsaved)}\n"
               + $"Use `{BridgeCommandTypes.DiscardScenes}` to load the files, or `{BridgeCommandTypes.SaveScenes}` to replace them.";

        static IEnumerable<Scene> GetLoadedScenes()
        {
            for (var index = 0; index < SceneManager.sceneCount; index++)
                if (SceneManager.GetSceneAt(index) is { isLoaded: true, path: { Length: > 0 } } scene)
                    yield return scene;
        }

        static bool IsUnimported(string assetPath, out FileVersion version)
            => TryReadVersion(assetPath, out version)
               && (imported.TryGetValue(assetPath, out var known) ? !known.Equals(version) : version.Time > domainLoadTime);

        static void RememberImported(string assetPath)
        {
            if (TryReadVersion(assetPath, out var version))
                imported[assetPath] = version;
        }

        static bool TryReadVersion(string assetPath, out FileVersion version)
        {
            var file = new FileInfo(FileUtil.GetPhysicalPath(assetPath));
            version = file.Exists ? new(file.LastWriteTimeUtc, file.Length) : default;
            return file.Exists;
        }

        readonly struct FileVersion : IEquatable<FileVersion>
        {
            internal readonly DateTime Time;
            readonly long length;

            internal FileVersion(DateTime time, long length)
            {
                Time = time;
                this.length = length;
            }

            public bool Equals(FileVersion other) => Time == other.Time && length == other.length;
        }

        sealed class ImportRecorder : AssetPostprocessor
        {
            static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
            {
                foreach (var path in importedAssets)
                    if (path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) || imported.ContainsKey(path))
                        RememberImported(path);
            }
        }
    }
}
