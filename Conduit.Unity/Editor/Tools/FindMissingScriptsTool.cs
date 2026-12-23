#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Conduit
{
    static class FindMissingScriptsTool
    {
        const double SecondsPerUpdate = 0.1;

        internal static async Task<string> FindMissingScriptsAsync(string assetPattern)
        {
            if (ConduitAssetPathUtility.ExpandAssetPaths(assetPattern, ".prefab", ".unity") is not { Length: > 0 } assetPaths)
                throw new ToolInputException($"No scenes or prefabs matched '{assetPattern}'.");

            using var pooledHits = ConduitPool.GetPooledList<MissingScriptHit>(out var hits);
            var pause = EditorApplication.timeSinceStartup + SecondsPerUpdate;
            foreach (var assetPath in assetPaths)
            {
                // a large project takes minutes, and Unity must stay usable meanwhile
                if (EditorApplication.timeSinceStartup >= pause)
                {
                    EditorWake.Signal();
                    await EditorWake.NextUpdateAsync();
                    pause = EditorApplication.timeSinceStartup + SecondsPerUpdate;
                }

                if (assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                    ScanPrefab(assetPath, hits);
                else
                    ScanScene(assetPath, hits);
            }

            if (hits.Count == 0)
                return $"No missing scripts found in {assetPaths.Length} asset(s).";

            var totalMissingScriptCount = 0;
            foreach (var hit in hits)
                totalMissingScriptCount += hit.MissingScriptCount;

            hits.Sort(static (left, right) =>
                {
                    var assetComparison = StringComparer.OrdinalIgnoreCase.Compare(left.AssetPath, right.AssetPath);
                    return assetComparison != 0
                        ? assetComparison
                        : StringComparer.OrdinalIgnoreCase.Compare(left.ObjectPath, right.ObjectPath);
                }
            );

            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            builder
                .Append("Scanned assets: ")
                .Append(assetPaths.Length)
                .AppendLine()
                .Append("Missing script hits: ")
                .Append(totalMissingScriptCount)
                .AppendLine()
                .AppendLine();

            string? currentAssetPath = null;
            foreach (var hit in hits)
            {
                if (!string.Equals(currentAssetPath, hit.AssetPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (currentAssetPath != null)
                        builder.AppendLine();

                    currentAssetPath = hit.AssetPath;
                    builder
                        .Append('[')
                        .Append(hit.AssetKind)
                        .Append("] ")
                        .AppendLine(currentAssetPath);
                }

                builder
                    .Append("- ")
                    .Append(hit.ObjectPath)
                    .Append(" (missing_scripts=")
                    .Append(hit.MissingScriptCount);
                if (!string.IsNullOrWhiteSpace(hit.NearestPrefabAssetPath)
                    && !string.Equals(hit.NearestPrefabAssetPath, hit.AssetPath, StringComparison.OrdinalIgnoreCase))
                    builder
                        .Append(", prefab_source=")
                        .Append(hit.NearestPrefabAssetPath);

                builder.AppendLine(")");
            }

            return builder.ToTrimmedString();
        }

        static void ScanScene(string scenePath, List<MissingScriptHit> hits)
        {
            var scene = EditorSceneManager.OpenPreviewScene(scenePath);
            try
            {
                using var pooledRoots = ConduitPool.GetPooledList<GameObject>(out var roots);
                scene.GetRootGameObjects(roots);
                foreach (var root in roots)
                    ScanHierarchy(root, scenePath, "Scene", hits);
            }
            finally
            {
                if (scene.IsValid())
                    EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        static void ScanPrefab(string prefabPath, List<MissingScriptHit> hits)
        {
            var root = PrefabUtility.LoadPrefabContents(prefabPath);
            try
            {
                ScanHierarchy(root, prefabPath, "Prefab", hits);
            }
            finally
            {
                if (root != null)
                    PrefabUtility.UnloadPrefabContents(root);
            }
        }

        static void ScanHierarchy(GameObject root, string assetPath, string assetKind, List<MissingScriptHit> hits)
        {
            using var pooledPending = ConduitPool.GetPooledList<Transform>(out var pending);
            pending.Add(root.transform);
            while (pending.Count > 0)
            {
                var lastIndex = pending.Count - 1;
                var transform = pending[lastIndex];
                pending.RemoveAt(lastIndex);
                var gameObject = transform.gameObject;
                var count = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(gameObject);
                if (count > 0)
                    hits.Add(
                        new(
                            assetPath,
                            assetKind,
                            ConduitHierarchyPathUtility.BuildHierarchyPath(transform),
                            count,
                            PrefabUtility.IsPartOfPrefabInstance(gameObject)
                                ? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(gameObject)
                                : null
                        )
                    );

                for (var childIndex = transform.childCount - 1; childIndex >= 0; --childIndex)
                    pending.Add(transform.GetChild(childIndex));
            }
        }

        readonly struct MissingScriptHit
        {
            internal MissingScriptHit(
                string assetPath,
                string assetKind,
                string objectPath,
                int missingScriptCount,
                string? nearestPrefabAssetPath)
            {
                AssetPath = assetPath;
                AssetKind = assetKind;
                ObjectPath = objectPath;
                MissingScriptCount = missingScriptCount;
                NearestPrefabAssetPath = nearestPrefabAssetPath;
            }

            internal string AssetPath { get; }
            internal string AssetKind { get; }
            internal string ObjectPath { get; }
            internal int MissingScriptCount { get; }
            internal string? NearestPrefabAssetPath { get; }
        }
    }
}
