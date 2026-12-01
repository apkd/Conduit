#nullable enable

using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;
using PrefabStageUtility = UnityEditor.SceneManagement.PrefabStageUtility;

namespace Conduit
{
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
                throw new InvalidOperationException("Resolved object was null.");

            if (target is Material material)
                return MaterialJsonOverwrite.Apply(material, json);

            if (TryOverwriteOpenPrefabStageObject(target, json))
                return target;

            if (target is GameObject or Component && PrefabUtility.IsPartOfPrefabAsset(target))
                return OverwritePrefabAssetObject(target, json);

            if (target is GameObject or Component)
            {
                afterJson = OverwriteSceneObject(target, json, beforeJson);
                return target;
            }

            OverwritePersistentObject(target, json);
            return target;
        }

        static bool TryOverwriteOpenPrefabStageObject(Object target, string json)
        {
            var gameObject = target.AsGameObject();
            if (gameObject == null)
                return false;

            var prefabStage = PrefabStageUtility.GetPrefabStage(gameObject);
            if (prefabStage == null)
                return false;

            Undo.RecordObject(target, UndoName);
            SceneObjectJson.Overwrite(target, json);
            ApplyGameObjectNameOverwrite(target, json);
            MarkPrefabOverrideIfNeeded(target);
            EditorSceneManager.MarkSceneDirty(prefabStage.scene);
            ConduitSceneCommandUtility.SavePrefabStage(prefabStage);
            AssetDatabase.SaveAssets();
            return true;
        }

        static Object OverwritePrefabAssetObject(Object target, string json)
        {
            if (AssetDatabase.GetAssetPath(target) is not { Length: > 0 } assetPath)
                throw new InvalidOperationException("Could not resolve prefab asset path for overwrite target.");

            var id = GlobalObjectId.GetGlobalObjectIdSlow(target);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            bool inStage = stage != null && stage.assetPath == assetPath;
            var root = inStage ? stage!.prefabContentsRoot : PrefabUtility.LoadPrefabContents(assetPath);
            try
            {
                var editable = FindPrefabTarget(root, target);
                Undo.RecordObject(editable, UndoName);
                EditorJsonUtility.FromJsonOverwrite(json, editable);
                ApplyGameObjectNameOverwrite(editable, json);
                MarkPrefabOverrideIfNeeded(editable);
                if (inStage)
                    EditorSceneManager.MarkSceneDirty(stage!.scene);
                PrefabUtility.SaveAsPrefabAsset(root, assetPath, out var saved);
                if (!saved)
                    throw new InvalidOperationException($"Failed to save prefab '{assetPath}'.");
                AssetDatabase.SaveAssets();
                return GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id)
                       ?? throw new InvalidOperationException($"Could not reload prefab object '{id}'.");
            }
            finally
            {
                if (!inStage)
                    PrefabUtility.UnloadPrefabContents(root);
            }
        }

        static string OverwriteSceneObject(Object target, string json, string beforeJson)
        {
            var gameObject = target.AsGameObject()
                             ?? throw new InvalidOperationException("Could not resolve the owning scene object.");

            var scene = gameObject.scene;
            if (!scene.IsValid() || !scene.isLoaded)
                throw new InvalidOperationException("Resolved scene object does not belong to a loaded scene.");

            Undo.RecordObject(target, UndoName);
            SceneObjectJson.Overwrite(target, json);
            ApplyGameObjectNameOverwrite(target, json);
            MarkPrefabOverrideIfNeeded(target);
            var afterJson = SceneObjectJson.ToJson(target);
            if (beforeJson != afterJson)
                EditorSceneManager.MarkSceneDirty(scene);

            return afterJson;
        }

        static void OverwritePersistentObject(Object target, string json)
        {
            SerializedJsonValueDecoder.ValidateEditablePersistentAsset(target);

            Undo.RecordObject(target, UndoName);
            EditorJsonUtility.FromJsonOverwrite(json, target);
            EditorUtility.SetDirty(target);
            AssetDatabase.SaveAssets();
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
                throw new InvalidOperationException($"Prefab object '{target.name}' has no file ID.");
            Object[] candidates = target is GameObject
                ? Array.ConvertAll(root.GetComponentsInChildren<Transform>(true), transform => (Object)transform.gameObject)
                : root.GetComponentsInChildren(target.GetType(), true);

            Object? match = null;
            foreach (var candidate in candidates)
            {
                if (getPrefabFileId(candidate) != fileId)
                    continue;
                if (match != null)
                    throw new InvalidOperationException($"Ambiguous prefab file ID {fileId}.");
                match = candidate;
            }

            return match ?? throw new InvalidOperationException($"Could not identify prefab object with file ID {fileId}.");
        }

        static void MarkPrefabOverrideIfNeeded(Object target)
        {
            if (PrefabUtility.IsPartOfPrefabInstance(target))
                PrefabUtility.RecordPrefabInstancePropertyModifications(target);
        }
    }
}
