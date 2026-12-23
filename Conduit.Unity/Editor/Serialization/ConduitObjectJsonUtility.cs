#nullable enable

using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Conduit
{
    static class ConduitObjectJsonUtility
    {
        internal static string ToJson(string query)
        {
            var target = ConduitSearchUtility.ResolveTarget(query).RequireTarget();
            if (TryGetSceneAssetPath(target, out var sceneAssetPath))
            {
                throw new ToolInputException(
                    $"Target scene '{sceneAssetPath}' cannot be safely and sensibly converted to JSON. " +
                    "Use the `show` tool to display a compact representation of the scene. " +
                    "(Note that the scene needs to be opened to show its contents.) " +
                    "After that, you can use `to_json` and `from_json_overwrite` targeting specific scene objects."
                );
            }

            return SceneObjectJson.ToJson(target);
        }

        internal static string FromJsonOverwrite(string query, string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new ToolInputException("JSON payload was empty.");

            var target = ConduitSearchUtility.ResolveTarget(query).RequireTarget();
            if (ShouldRejectSceneObjectOverwrite(EditorApplication.isPlaying, target))
                throw new ToolInputException(
                    "`from_json_overwrite` cannot modify Editor scene objects during play mode."
                );

            var beforeJson = SceneObjectJson.ToJson(target);
            var payload = JsonOverwritePayload.Normalize(target, json, beforeJson);
            var updatedTarget = UnityObjectJsonOverwrite.Apply(target, payload, beforeJson, out var afterJson);
            afterJson ??= SceneObjectJson.ToJson(updatedTarget);
            using var pooledPaths = ConduitPool.GetPooledList<string>(out var changedPaths);
            SerializedJsonDiff.CollectChangedPaths(beforeJson, afterJson, changedPaths);
            var report = SerializedJsonDiff.FormatChangedPathList(changedPaths);
            var gameObject = updatedTarget.AsGameObject();
            if (changedPaths.Count == 0 || gameObject == null)
                return report;

            if (PrefabUtility.IsPartOfNonAssetPrefabInstance(gameObject))
                report += $"\nRecorded as overrides on this instance of {PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(gameObject)}. "
                          + "Edit the prefab asset to change every instance.";
            if (PrefabStageUtility.GetPrefabStage(gameObject) is { } stage)
                report += $"\nThe object is open in Prefab Mode. Use `{BridgeCommandTypes.SaveScenes}` to write its changes to {stage.assetPath}.";
            return report;
        }

        internal static bool ShouldRejectSceneObjectOverwrite(bool isPlaying, Object target) =>
            isPlaying
            && target is GameObject or Component
            && !EditorUtility.IsPersistent(target);

        static bool TryGetSceneAssetPath(Object target, out string sceneAssetPath)
        {
            sceneAssetPath = AssetDatabase.GetAssetPath(target);
            return target != null
                   && EditorUtility.IsPersistent(target)
                   && sceneAssetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);
        }
    }
}
