#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class ConduitSceneCommandUtility
    {
        const string RecoveryDirectoryPath = "Assets/_Recovery";
        const string UnmarkedEditsHint = " A scene stays clean when a script changes it without `Undo.RecordObject` or `EditorSceneManager.MarkSceneDirty`. "
                                         + "Pass `scenePath` to include such changes.";
        static readonly MethodInfo? discardStageChanges = typeof(Stage).GetMethod("DiscardChanges", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>Lists open scenes, and the prefab in Prefab Mode, that have unsaved changes.</summary>
        internal static string[] GetDirtySceneDescriptions()
        {
            using var pooled = ConduitPool.GetPooledList<string>(out var dirtyScenes);

            var sceneCount = SceneManager.sceneCount;
            for (int i = 0; i < sceneCount; i++)
                if (SceneManager.GetSceneAt(i) is { isDirty: true } scene)
                    dirtyScenes.Add(GetSceneDisplayName(scene));
            if (GetDirtyPrefabStage() is { } stage)
                dirtyScenes.Add(Describe(stage));

            return dirtyScenes.ToArray();
        }

        // Unity asks about unsaved changes when it leaves a prefab, so only the current one can have them
        internal static PrefabStage? GetDirtyPrefabStage()
            => PrefabStageUtility.GetCurrentPrefabStage() is { } stage && stage.scene.isDirty ? stage : null;

        internal static string Describe(PrefabStage stage) => $"Prefab Mode: {stage.assetPath}";

        internal static string SaveScenes(string? targetScenePath)
        {
            if (string.IsNullOrWhiteSpace(targetScenePath))
                return SaveAllDirtyScenes();

            if (FindPrefabStage(targetScenePath) is { } stage)
            {
                RecordPrefabInstanceChanges(stage.scene);
                SavePrefabStage(stage);
                return $"Saved prefab: {stage.assetPath}";
            }

            var scene = GetOpenScene(targetScenePath!);
            RecordPrefabInstanceChanges(scene);
            if (!EditorSceneManager.SaveScene(scene))
                throw new InvalidOperationException($"Failed to save scene `{scene.path}`.");

            return $"Saved scene: {scene.path}";
        }

        /// <summary>Unity saves only recorded changes of prefab instances, and does not record plain property writes by itself.</summary>
        static void RecordPrefabInstanceChanges(Scene scene)
        {
            foreach (var root in scene.GetRootGameObjects())
                foreach (var component in root.GetComponentsInChildren<Component>(includeInactive: true))
                {
                    if (component == null || !PrefabUtility.IsPartOfPrefabInstance(component))
                        continue; // null if the script is missing

                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                    if (component is Transform)
                        PrefabUtility.RecordPrefabInstancePropertyModifications(component.gameObject);
                }
        }

        static void SavePrefabStage(PrefabStage prefabStage)
        {
            if (prefabStage.prefabContentsRoot == null || string.IsNullOrWhiteSpace(prefabStage.assetPath))
                throw new InvalidOperationException("Current prefab stage does not expose a saveable prefab root.");

            PrefabUtility.SaveAsPrefabAsset(prefabStage.prefabContentsRoot, prefabStage.assetPath, out bool saved);
            if (!saved)
                throw new InvalidOperationException($"Failed to save prefab `{prefabStage.assetPath}`.");
            prefabStage.ClearDirtiness();
        }

        internal static string DiscardScenes(string? targetScenePath)
        {
            if (string.IsNullOrWhiteSpace(targetScenePath))
                return DiscardAllDirtyScenes();

            if (FindPrefabStage(targetScenePath) is { } stage)
            {
                DiscardPrefabStage(stage);
                return $"Discarded prefab changes: {stage.assetPath}";
            }

            var scene = GetOpenScene(targetScenePath!);
            if (GetDirtyPrefabStage() is { } dirtyStage)
                throw new ToolInputException($"Loading a scene closes Prefab Mode, which has unsaved changes to `{dirtyStage.assetPath}`. Call `save_scenes` or `discard_scenes` with this path first.");

            var scenePath = scene.path;
            ReloadScenes(new[] { scenePath });
            return $"Discarded scene changes: {scenePath}";
        }

        internal static string BuildDirtySceneDiagnostic(string commandType)
        {
            if (GetDirtySceneDescriptions() is not { Length: > 0 } dirtyScenes)
                return string.Empty;

            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            builder.Append("Cannot run `");
            builder.Append(commandType);
            builder.AppendLine("` while scenes have unsaved changes.");
            builder.AppendLine("Dirty scenes:");
            for (var index = 0; index < dirtyScenes.Length; index++)
            {
                builder.Append("- ");
                builder.AppendLine(dirtyScenes[index]);
            }

            builder.Append("Use `");
            builder.Append(BridgeCommandTypes.SaveScenes);
            builder.Append("` to save them or `");
            builder.Append(BridgeCommandTypes.DiscardScenes);
            builder.Append("` to discard them.");
            return builder.ToString();
        }

        /// <summary>Loads open scenes from disk again, and runs an action while they are not loaded.</summary>
        internal static void ReloadScenes(IReadOnlyCollection<string> paths, Action? whileUnloaded = null)
        {
            var activePath = SceneManager.GetActiveScene().path;
            using var pooled = ConduitPool.GetPooledList<string>(out var failures);
            // Unity cannot unload its last scene
            var placeholder = paths.Count == SceneManager.loadedSceneCount
                ? EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive)
                : default;
            try
            {
                // an unloaded scene keeps its position in the hierarchy
                foreach (var path in paths)
                    if (!EditorSceneManager.CloseScene(SceneManager.GetSceneByPath(path), removeScene: false))
                        throw new InvalidOperationException($"Failed to unload scene `{path}`.");
                whileUnloaded?.Invoke();
            }
            finally
            {
                foreach (var path in paths)
                    try
                    {
                        EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                    }
                    catch (Exception exception)
                    {
                        ConduitDiagnostics.Error($"Could not load scene '{path}' again.", exception);
                        failures.Add($"{path}: {exception.Message}");
                    }

                if (SceneManager.GetSceneByPath(activePath) is { isLoaded: true } active)
                    SceneManager.SetActiveScene(active);
                if (placeholder.IsValid() && SceneManager.loadedSceneCount > 1)
                    EditorSceneManager.CloseScene(placeholder, removeScene: true);
            }

            if (failures.Count > 0)
                throw new InvalidOperationException($"These scenes could not be loaded again:\n- {string.Join("\n- ", failures)}");
        }

        static string SaveAllDirtyScenes()
        {
            using var pooledSaved = ConduitPool.GetPooledList<string>(out var savedScenes);
            using var pooledCreated = ConduitPool.GetPooledList<string>(out var createdScenes);
            var sceneCount = SceneManager.sceneCount;
            for (int i = 0; i < sceneCount; i++)
            {
                if (SceneManager.GetSceneAt(i) is not { isDirty: true } scene)
                    continue;

                var scenePath = scene.path;
                if (string.IsNullOrWhiteSpace(scenePath))
                {
                    var tempPath = CreateTempScenePath();
                    if (!EditorSceneManager.SaveScene(scene, tempPath))
                        throw new InvalidOperationException($"Failed to save untitled scene to `{tempPath}`.");

                    createdScenes.Add(tempPath);
                    savedScenes.Add(tempPath);
                    continue;
                }

                if (!EditorSceneManager.SaveScene(scene))
                    throw new InvalidOperationException($"Failed to save scene `{scenePath}`.");

                savedScenes.Add(scenePath);
            }

            if (GetDirtyPrefabStage() is { } stage)
            {
                SavePrefabStage(stage);
                savedScenes.Add(Describe(stage));
            }

            return BuildSaveSummary(savedScenes, createdScenes);
        }

        static string DiscardAllDirtyScenes()
        {
            var discardedScenes = GetDirtySceneDescriptions();
            if (discardedScenes.Length == 0)
                return "No dirty scenes to discard." + UnmarkedEditsHint;

            // the prefab comes first, because loading a scene closes Prefab Mode
            if (GetDirtyPrefabStage() is { } stage)
                DiscardPrefabStage(stage);

            var dirty = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Where(static scene => scene.isDirty).ToArray();
            foreach (var scene in dirty)
                if (string.IsNullOrWhiteSpace(scene.path))
                    CloseUntitledScene(scene);
            if (dirty.Select(static scene => scene.path).Where(static path => !string.IsNullOrWhiteSpace(path)).ToArray() is { Length: > 0 } paths)
                ReloadScenes(paths);

            Array.Sort(discardedScenes, StringComparer.Ordinal);
            return "Discarded scene changes:\n- " + string.Join("\n- ", discardedScenes);
        }

        static void DiscardPrefabStage(PrefabStage stage)
        {
            if (discardStageChanges == null)
            {
                stage.ClearDirtiness();
                StageUtility.GoToMainStage();
                return;
            }

            EditorSceneManager.MarkSceneDirty(stage.scene); // Unity ignores the request for a clean prefab
            discardStageChanges.Invoke(stage, null);
        }

        static void CloseUntitledScene(Scene scene)
        {
            if (SceneManager.sceneCount == 1)
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            else if (!EditorSceneManager.CloseScene(scene, removeScene: true))
                throw new InvalidOperationException($"Failed to discard untitled scene `{scene.name}`.");
        }

        static PrefabStage? FindPrefabStage(string? assetPath)
            => PrefabStageUtility.GetCurrentPrefabStage() is { } stage && string.Equals(stage.assetPath, assetPath, StringComparison.OrdinalIgnoreCase)
                ? stage : null;

        static Scene GetOpenScene(string targetScenePath)
        {
            var sceneCount = SceneManager.sceneCount;
            var openScenes = new string[sceneCount];
            for (var sceneIndex = 0; sceneIndex < sceneCount; sceneIndex++)
            {
                var scene = SceneManager.GetSceneAt(sceneIndex);
                if (string.Equals(scene.path, targetScenePath, StringComparison.OrdinalIgnoreCase))
                    return scene.isLoaded ? scene : throw new ToolInputException($"Scene `{scene.path}` is not loaded.");

                openScenes[sceneIndex] = GetSceneDisplayName(scene);
            }

            throw new ToolInputException($"Scene `{targetScenePath}` is not open. Open scenes: {string.Join(", ", openScenes)}.");
        }

        static string BuildSaveSummary(List<string> savedScenes, List<string> createdScenes)
        {
            if (savedScenes.Count == 0)
                return "No dirty scenes to save." + UnmarkedEditsHint;

            savedScenes.Sort(StringComparer.Ordinal);
            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            builder.AppendLine("Saved scenes:");
            for (var index = 0; index < savedScenes.Count; index++)
            {
                builder.Append("- ");
                builder.AppendLine(savedScenes[index]);
            }

            if (createdScenes.Count > 0)
            {
                createdScenes.Sort(StringComparer.Ordinal);
                builder.AppendLine("Created scene files:");
                for (var index = 0; index < createdScenes.Count; index++)
                {
                    builder.Append("- ");
                    builder.AppendLine(createdScenes[index]);
                }
            }

            return builder.ToTrimmedString();
        }

        static string CreateTempScenePath()
        {
            Directory.CreateDirectory(Path.Combine(Application.dataPath, "_Recovery"));

            for (var index = 1; index < int.MaxValue; index++)
            {
                var candidate = $"{RecoveryDirectoryPath}/TempScene_{index}.unity";
                if (!System.IO.File.Exists(candidate))
                    return candidate;
            }

            throw new InvalidOperationException("Could not allocate a temporary scene path.");
        }

        static string GetSceneDisplayName(Scene scene)
            => ConduitHierarchyPathUtility.FormatScenePath(scene, "untitled");
    }
}
