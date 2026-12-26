#nullable enable

using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Conduit
{
    /// <summary>Records the user's open scenes and cleans up after interrupted Play Mode test runs.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class OpenSceneRecorder
    {
        static readonly string projectPath = ConduitAssetPathUtility.GetProjectRootPath();
        static readonly string recordPath = OpenSceneRecord.GetPath(projectPath);
        static string? written;
        static bool checkedTestScenes;

        /// <summary>Runs about once a second, and right before Play Mode, which backs up the scenes as they are then.</summary>
        internal static void Update()
        {
            // tests and Play Mode replace the user's scenes for a while
            if (EditorApplication.isPlaying || EditorApplication.isCompiling || EditorApplication.isUpdating
                || ConduitToolRunner.IsTestRunnerActive())
                return;

            try
            {
                if (!checkedTestScenes && !EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    checkedTestScenes = true;
                    CleanUpTestScenes();
                }
                Record();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ConduitDiagnostics.Warn($"Could not record the open scenes: {exception.Message}");
            }
        }

        static void Record()
        {
            var json = JsonUtility.ToJson(new OpenSceneRecord
            {
                scenes = EditorSceneManager.GetSceneManagerSetup().Select((scene, index) => new OpenScene
                {
                    path = scene.path,
                    is_loaded = scene.isLoaded,
                    is_active = scene.isActive,
                    is_sub_scene = scene.isSubScene,
                    is_dirty = SceneManager.GetSceneAt(index).isDirty, // untitled scenes share an empty path
                }).ToArray(),
            });
            if (json == written)
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(recordPath)!);
            File.WriteAllText(recordPath, json);
            written = json;
        }

        // the test framework creates one scene per Play Mode run and deletes it only when the run finishes
        static void CleanUpTestScenes()
        {
            var leftovers = Directory.GetFiles(Application.dataPath, "InitTestScene*.unity")
                .Select(path => "Assets/" + Path.GetFileName(path))
                .Where(IsTestScene)
                .ToArray();
            if (leftovers.Length == 0)
                return;

            if (leftovers.Contains(SceneManager.GetActiveScene().path))
                ReopenRecordedScenes();
            foreach (var path in leftovers)
                if (!SceneManager.GetSceneByPath(path).IsValid())
                    AssetDatabase.DeleteAsset(path);
            ConduitDiagnostics.Info($"Removed {leftovers.Length} scenes left by interrupted test runs.");
        }

        static void ReopenRecordedScenes()
        {
            var scenes = File.Exists(recordPath)
                ? JsonUtility.FromJson<OpenSceneRecord>(File.ReadAllText(recordPath)).scenes
                    .Where(scene => scene.path.Length > 0 && !IsTestScene(scene.path) && AssetDatabase.LoadAssetAtPath<SceneAsset>(scene.path) != null)
                    .ToArray()
                : Array.Empty<OpenScene>();
            if (scenes.Any(scene => scene.is_active && scene.is_loaded))
                EditorSceneManager.RestoreSceneManagerSetup(Array.ConvertAll(scenes, scene => new SceneSetup
                {
                    path = scene.path,
                    isLoaded = scene.is_loaded,
                    isActive = scene.is_active,
                    isSubScene = scene.is_sub_scene,
                }));
            else
                EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects);
        }

        static bool IsTestScene(string path)
            => path.StartsWith("Assets/InitTestScene", StringComparison.Ordinal)
               && path.EndsWith(".unity", StringComparison.Ordinal)
               && Guid.TryParse(path["Assets/InitTestScene".Length..^".unity".Length], out _);
    }
}
