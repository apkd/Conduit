#nullable enable

using System.Text;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
    static partial class ShowTool
    {
        static void AppendPrefabInstance(StringBuilder builder, GameObject gameObject)
        {
            if (!PrefabUtility.IsPartOfPrefabInstance(gameObject))
                return;

            var assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(gameObject);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            if (prefab == null)
                builder.Append("Prefab instance: its prefab asset is missing");
            else
            {
                var basePrefab = PrefabUtility.GetCorrespondingObjectFromSource(prefab);
                var basePath = basePrefab == null ? null : AssetDatabase.GetAssetPath(basePrefab);
                if (assetPath == AssetDatabase.GetAssetPath(gameObject))
                    builder.Append("Variant of: ").Append(basePath);
                else
                    builder.Append("Prefab instance: ").Append(assetPath).Append(basePath == null ? "" : $" (variant of {basePath})");
            }
            builder.AppendLine();

            var root = PrefabUtility.GetNearestPrefabInstanceRoot(gameObject);
            if (root != null && root != gameObject)
                builder.Append("Prefab instance root: ")
                    .AppendLine(ConduitHierarchyPathUtility.BuildHierarchyPath(root.transform));
        }

        static void AppendRemovedComponents(StringBuilder builder, GameObject gameObject)
        {
            if (EditorUtility.IsPersistent(gameObject)
                || PrefabUtility.GetNearestPrefabInstanceRoot(gameObject) is var root && root == null)
                return;

            foreach (var removed in PrefabUtility.GetRemovedComponents(root))
                if (removed.containingInstanceGameObject == gameObject)
                    builder.Append("  - ")
                        .Append(removed.assetComponent.GetType().FullName)
                        .AppendLine(" (removed from this instance)");
        }

        static string FormatOverride(SerializedProperty property)
            => property is { prefabOverride: true, isDefaultOverride: false } ? " (override)" : string.Empty;
    }
}
