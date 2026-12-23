#nullable enable

using System;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Conduit
{
    static class ConduitObjectJsonUtility
    {
        internal static string ToJson(string query)
        {
            var matches = ConduitSearchUtility.Resolve(query);
            if (matches.Count == 0)
                return ConduitSearchUtility.FormatNoMatches(query);

            if (matches.Count > 1)
                return ConduitSearchUtility.FormatMatches(matches, includeHint: true);

            var target = matches[0].RequireTarget();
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

            var matches = ConduitSearchUtility.Resolve(query);
            if (matches.Count == 0)
                return ConduitSearchUtility.FormatNoMatches(query);

            if (matches.Count > 1)
                return ConduitSearchUtility.FormatMatches(matches, includeHint: true);

            var target = matches[0].RequireTarget();
            if (ShouldRejectSceneObjectOverwrite(EditorApplication.isPlaying, target))
                throw new ToolInputException(
                    "`from_json_overwrite` cannot modify Editor scene objects during play mode."
                );

            var normalizedJson = NormalizeOverwriteJson(target, json);
            var beforeJson = SceneObjectJson.ToJson(target);
            var updatedTarget = UnityObjectJsonOverwrite.Apply(target, normalizedJson, beforeJson, out var afterJson);
            afterJson ??= SceneObjectJson.ToJson(updatedTarget);
            using var pooledPaths = ConduitPool.GetPooledList<string>(out var changedPaths);
            SerializedJsonDiff.CollectChangedPaths(beforeJson, afterJson, changedPaths);
            var report = SerializedJsonDiff.FormatChangedPathList(changedPaths);
            var gameObject = updatedTarget.AsGameObject();
            return changedPaths.Count > 0 && gameObject != null && PrefabUtility.IsPartOfNonAssetPrefabInstance(gameObject)
                ? $"{report}\nRecorded as overrides on this instance of {PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(gameObject)}. "
                  + "Edit the prefab asset to change every instance."
                : report;
        }

        internal static bool ShouldRejectSceneObjectOverwrite(bool isPlaying, Object target) =>
            isPlaying
            && target is GameObject or Component
            && !EditorUtility.IsPersistent(target);

        static string NormalizeOverwriteJson(Object target, string json)
        {
            if (!TypedJsonWrapper.TryUnwrap(target, json, out var unwrappedJson, out var wrapperTypeName))
                return json;

            if (wrapperTypeName != null)
                throw new ToolInputException(
                    $"JSON wrapper '{wrapperTypeName}' does not match target type '{target.GetType().Name}'."
                );

            return target is Material ? unwrappedJson : json;
        }

        static bool TryGetSceneAssetPath(Object target, out string sceneAssetPath)
        {
            sceneAssetPath = AssetDatabase.GetAssetPath(target);
            return target != null
                   && EditorUtility.IsPersistent(target)
                   && sceneAssetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);
        }
    }
}
