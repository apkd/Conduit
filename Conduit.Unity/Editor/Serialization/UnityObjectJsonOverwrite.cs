#nullable enable

using System;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
using PrefabStageUtility = UnityEditor.SceneManagement.PrefabStageUtility;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class UnityObjectJsonOverwrite
    {
        internal const string UndoName = "Conduit From Json Overwrite";
        // prefab stages use file ID hints to map their editable contents back to the asset
        static readonly Func<Object, ulong> getPrefabFileId = (Func<Object, ulong>)Delegate.CreateDelegate(
            typeof(Func<Object, ulong>), typeof(Unsupported), "GetOrGenerateFileIDHint");

        internal static Object Apply(
            Object target,
            string json,
            string beforeJson,
            out string? afterJson)
        {
            afterJson = null;
            if (target == null)
                throw new ToolInputException("Resolved object was null.");

            var stage = target.AsGameObject() is { } owner ? PrefabStageUtility.GetPrefabStage(owner) : null;
            ThrowIfPackageIsImmutable(stage != null ? stage.assetPath : AssetDatabase.GetAssetPath(target));

            if (target is Material material)
                return MaterialJsonOverwrite.Apply(material, json);

            if (target is GameObject or Component && PrefabUtility.IsPartOfPrefabAsset(target))
                return OverwritePrefabAssetObject(target, json);

            if (target is GameObject or Component)
            {
                afterJson = OverwriteSceneObject(target, json, beforeJson);
                return target;
            }

            OverwritePersistentObject(target, json, beforeJson);
            return target;
        }

        // unity lets these files change, but the Package Manager can replace them at any time
        static void ThrowIfPackageIsImmutable(string assetPath)
        {
            if (assetPath.Length > 0
                && PackageInfo.FindForAssetPath(assetPath) is { source: not (PackageSource.Embedded or PackageSource.Local) } package)
                throw new ToolInputException(
                    $"`{assetPath}` belongs to the read-only package `{package.name}@{package.version}` ({package.source}). "
                    + $"Copy the asset into `Assets`, or move the package into `Packages/{package.name}`, then edit that copy."
                );
        }

        static Object OverwritePrefabAssetObject(Object target, string json)
        {
            if (AssetDatabase.GetAssetPath(target) is not { Length: > 0 } assetPath)
                throw new ToolInputException("Could not resolve prefab asset path for overwrite target.");
            // Unity loads an open prefab again when its asset changes
            if (ConduitSceneCommandUtility.GetDirtyPrefabStage()?.assetPath == assetPath)
                throw new ToolInputException(
                    $"Prefab Mode has unsaved changes to `{assetPath}`. Call `{BridgeCommandTypes.SaveScenes}` or `{BridgeCommandTypes.DiscardScenes}` first, "
                    + "or edit the object that is open in Prefab Mode.");

            var id = GlobalObjectId.GetGlobalObjectIdSlow(target);
            var root = PrefabUtility.LoadPrefabContents(assetPath);
            try
            {
                var editable = FindPrefabTarget(root, target);
                Undo.RecordObject(editable, UndoName);
                EditorJsonUtility.FromJsonOverwrite(json, editable);
                ApplyGameObjectNameOverwrite(editable, json);
                JsonOverwritePayload.ThrowIfIgnored(json, EditorJsonUtility.ToJson(editable));
                MarkPrefabOverrideIfNeeded(editable);
                PrefabUtility.SaveAsPrefabAsset(root, assetPath, out var saved);
                if (!saved)
                    throw new ToolInputException($"Failed to save prefab `{assetPath}`.");
                return GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id)
                       ?? throw new ToolInputException($"Could not reload prefab object `{id}`.");
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

        // also covers objects in Prefab Mode, which has a scene of its own
        static string OverwriteSceneObject(Object target, string json, string beforeJson)
        {
            var gameObject = target.AsGameObject()
                             ?? throw new ToolInputException("Could not resolve the owning scene object.");

            var scene = gameObject.scene;
            if (!scene.IsValid() || !scene.isLoaded)
                throw new ToolInputException("Resolved scene object does not belong to a loaded scene.");

            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            Undo.RecordObject(target, UndoName);
            string afterJson;
            try
            {
                SceneObjectJson.Overwrite(target, json);
                ApplyGameObjectNameOverwrite(target, json);
                afterJson = SceneObjectJson.ToJson(target);
                JsonOverwritePayload.ThrowIfIgnored(json, afterJson);
            }
            catch
            {
                Undo.RevertAllDownToGroup(group); // the first fields may already have changed
                throw;
            }
            MarkPrefabOverrideIfNeeded(target);
            if (beforeJson != afterJson)
                EditorSceneManager.MarkSceneDirty(scene);

            return afterJson;
        }

        static void OverwritePersistentObject(Object target, string json, string beforeJson)
        {
            SerializedJsonValueDecoder.ValidateEditablePersistentAsset(target);

            Undo.RecordObject(target, UndoName);
            EditorJsonUtility.FromJsonOverwrite(json, target);
            try
            {
                JsonOverwritePayload.ThrowIfIgnored(json, EditorJsonUtility.ToJson(target));
            }
            catch
            {
                EditorJsonUtility.FromJsonOverwrite(beforeJson, target);
                throw;
            }
            EditorUtility.SetDirty(target);
            SelectiveAssetSave.Save(target);
        }

        static void ApplyGameObjectNameOverwrite(Object target, string json)
        {
            if (target is GameObject gameObject && SerializedJsonDiff.TryReadRootNameOverwrite(json, out var name))
                gameObject.name = name;
        }

        static Object FindPrefabTarget(GameObject root, Object target)
        {
            var fileId = Unsupported.GetLocalIdentifierInFileForPersistentObject(target);
            if (fileId == 0)
                throw new ToolInputException($"Prefab object `{target.name}` has no file ID.");
            Object[] candidates = target is GameObject
                ? Array.ConvertAll(root.GetComponentsInChildren<Transform>(true), transform => (Object)transform.gameObject)
                : root.GetComponentsInChildren(target.GetType(), true);

            Object? match = null;
            foreach (var candidate in candidates)
            {
                if (getPrefabFileId(candidate) != fileId)
                    continue;
                if (match != null)
                    throw new ToolInputException($"Ambiguous prefab file ID {fileId}.");
                match = candidate;
            }

            return match ?? throw new ToolInputException($"Could not identify prefab object with file ID {fileId}.");
        }

        static void MarkPrefabOverrideIfNeeded(Object target)
        {
            if (PrefabUtility.IsPartOfPrefabInstance(target))
                PrefabUtility.RecordPrefabInstancePropertyModifications(target);
        }
    }
}
