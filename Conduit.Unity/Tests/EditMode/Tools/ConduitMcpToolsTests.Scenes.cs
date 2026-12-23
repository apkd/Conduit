#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NUnit.Framework;
using Conduit;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

public sealed partial class ConduitMcpToolsTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void SceneDiskChanges_ReloadCleanScenesAndPreserveDirtyScenes(bool dirty)
    {
        var assetPath = ConduitTestAssets.GetTemporaryPath("UnitTests", $"DiskChange_{Guid.NewGuid():N}.unity");
        CreateTemporaryScreenshotSceneAsset(assetPath);
        ConduitOpenSceneDiskChangeGuard.Initialize();
        var scene = EditorSceneManager.OpenScene(assetPath, OpenSceneMode.Additive);
        AssetDatabase.DisallowAutoRefresh();
        try
        {
            var originalName = scene.GetRootGameObjects().Single().name;
            var diskName = originalName + "ChangedOnDisk";
            if (dirty)
            {
                scene.GetRootGameObjects().Single().name = "UnsavedSceneChange";
                EditorSceneManager.MarkSceneDirty(scene);
            }

            File.WriteAllText(assetPath, File.ReadAllText(assetPath).Replace($"m_Name: {originalName}", $"m_Name: {diskName}"));
            var now = EditorApplication.timeSinceStartup + 10;
            ConduitOpenSceneDiskChangeGuard.CheckForSceneChanges(now);
            Assert.That(scene.GetRootGameObjects().Single().name, Is.EqualTo(dirty ? "UnsavedSceneChange" : originalName));

            ConduitOpenSceneDiskChangeGuard.CheckForSceneChanges(now + 10);
            scene = SceneManager.GetSceneByPath(assetPath);
            Assert.That(scene.GetRootGameObjects().Single().name, Is.EqualTo(dirty ? "UnsavedSceneChange" : diskName));
            Assert.That(scene.isDirty, Is.EqualTo(dirty));

            ConduitOpenSceneDiskChangeGuard.CheckForSceneChanges(now + 20);
            scene = SceneManager.GetSceneByPath(assetPath);
            Assert.That(scene.GetRootGameObjects().Single().name, Is.EqualTo(dirty ? "UnsavedSceneChange" : diskName));
            Assert.That(scene.isDirty, Is.EqualTo(dirty));
        }
        finally
        {
            try
            {
                scene = SceneManager.GetSceneByPath(assetPath);
                if (scene.isLoaded)
                    EditorSceneManager.CloseScene(scene, true);

                DeleteTemporaryAsset(assetPath);
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }
    }

    [Test]
    public void SceneDiskChanges_ReloadCleanSceneNextToADirtyOne()
    {
        var paths = new[] { "Clean", "Dirty" }
            .Select(name => ConduitTestAssets.GetTemporaryPath("UnitTests", $"DiskChange{name}_{Guid.NewGuid():N}.unity"))
            .ToArray();
        ConduitOpenSceneDiskChangeGuard.Initialize();
        AssetDatabase.DisallowAutoRefresh();
        try
        {
            foreach (var path in paths)
            {
                CreateTemporaryScreenshotSceneAsset(path);
                EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            }
            GetRoot(paths[1]).name = "UnsavedSceneChange";
            EditorSceneManager.MarkSceneDirty(SceneManager.GetSceneByPath(paths[1]));
            foreach (var path in paths)
                File.WriteAllText(path, File.ReadAllText(path).Replace("m_Name: ScreenshotCube", "m_Name: ChangedOnDisk"));

            var now = EditorApplication.timeSinceStartup + 10;
            ConduitOpenSceneDiskChangeGuard.CheckForSceneChanges(now);
            ConduitOpenSceneDiskChangeGuard.CheckForSceneChanges(now + 10);

            Assert.That(paths.Select(path => GetRoot(path).name), Is.EqualTo(new[] { "ChangedOnDisk", "UnsavedSceneChange" }));
        }
        finally
        {
            foreach (var path in paths)
            {
                if (SceneManager.GetSceneByPath(path) is { isLoaded: true } scene)
                    EditorSceneManager.CloseScene(scene, true);
                DeleteTemporaryAsset(path);
            }
            AssetDatabase.AllowAutoRefresh();
        }

        static GameObject GetRoot(string path) => SceneManager.GetSceneByPath(path).GetRootGameObjects().Single();
    }

    [Test]
    public void SaveScenes_SavesDirtyOpenScene()
    {
        var assetPath = ConduitTestAssets.GetTemporaryPath(
            "UnitTests",
            $"SaveScene_{Guid.NewGuid():N}.unity"
        );
        CreateTemporaryScreenshotSceneAsset(assetPath);
        var scene = EditorSceneManager.OpenScene(assetPath, OpenSceneMode.Additive);
        try
        {
            EditorSceneManager.MarkSceneDirty(scene);

            var result = ConduitSceneCommandUtility.SaveScenes(assetPath);

            Assert.That(scene.isDirty, Is.False);
            Assert.That(result, Does.Contain("Saved scene"));
            Assert.That(result, Does.Contain(assetPath));
        }
        finally
        {
            if (scene.isLoaded)
                EditorSceneManager.CloseScene(scene, true);

            DeleteTemporaryAsset(assetPath);
        }
    }

    [Test]
    public void NamedSceneIsSavedAndDiscardedEvenIfUnityConsidersItClean()
    {
        var prefabPath = ConduitTestAssets.GetTemporaryPath("UnitTests", $"Unmarked_{Guid.NewGuid():N}.prefab");
        var scenePath = Path.ChangeExtension(prefabPath, ".unity");
        CreateTemporaryPrefab(prefabPath);
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        try
        {
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath), scene);
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);

            instance.transform.localPosition = Vector3.up * 3;
            Assert.That(scene.isDirty, Is.False);
            ConduitSceneCommandUtility.SaveScenes(scenePath);
            GetInstance().transform.localPosition = Vector3.up * 5;
            ConduitSceneCommandUtility.DiscardScenes(scenePath);
            Assert.That(GetInstance().transform.localPosition, Is.EqualTo(Vector3.up * 3));
        }
        finally
        {
            EditorSceneManager.CloseScene(SceneManager.GetSceneByPath(scenePath), true);
            DeleteTemporaryAsset(scenePath);
            DeleteTemporaryAsset(prefabPath);
        }

        GameObject GetInstance() => SceneManager.GetSceneByPath(scenePath).GetRootGameObjects().Single();
    }

    [Test]
    public void PrefabModeCountsAsUnsavedWork()
    {
        var path = ConduitTestAssets.GetTemporaryPath("UnitTests", $"Stage_{Guid.NewGuid():N}.prefab");
        CreateTemporaryPrefab(path);
        var stage = PrefabStageUtility.OpenPrefab(path);
        var autoSave = typeof(PrefabStage).GetProperty("autoSave", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var previousAutoSave = autoSave.GetValue(stage);
        autoSave.SetValue(stage, false);
        try
        {
            Assert.That(ConduitSceneCommandUtility.GetDirtySceneDescriptions(), Has.None.Contains(path));
            Edit(2);
            Assert.That(ConduitSceneCommandUtility.BuildDirtySceneDiagnostic(BridgeCommandTypes.Restart), Does.Contain(path));
            Assert.That(StatusTool.Status(), Does.Contain($"{path} [dirty]"));
            Assert.Throws<ToolInputException>(() => ConduitSceneCommandUtility.DiscardScenes(SceneAsset));

            var rootPath = $"{path}:{stage.prefabContentsRoot.name}";
            Assert.That(ConduitSearchUtility.Resolve(rootPath).Single().Target, Is.EqualTo(stage.prefabContentsRoot));
            Assert.That(ConduitSearchUtility.Resolve("/" + stage.prefabContentsRoot.name).Single().Location, Is.EqualTo(rootPath));

            ConduitSceneCommandUtility.SaveScenes(null);
            Assert.That(GetSavedHeight(), Is.EqualTo(2));
            Assert.That(ConduitSceneCommandUtility.GetDirtySceneDescriptions(), Has.None.Contains(path));

            Edit(4);
            var imported = false;
            Assert.That(TryImport(), Is.Null);
            Assert.That(imported, Is.True);
            imported = false;
            Assert.That(TryImport(path), Does.Contain(path));
            File.AppendAllText(path, "\n");
            Assert.That(TryImport(), Does.Contain(path));
            Assert.That(imported, Is.False);

            string? TryImport(params string[] reimportedPaths)
                => ConduitOpenSceneDiskChangeGuard.TryImport("refresh", reimportedPaths, () => imported = true);

            ConduitSceneCommandUtility.DiscardScenes(null);
            stage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.That(stage.assetPath, Is.EqualTo(path));
            Assert.That(stage.prefabContentsRoot.transform.localPosition.y, Is.EqualTo(2));
            Assert.That(ConduitSceneCommandUtility.GetDirtyPrefabStage(), Is.Null);
        }
        finally
        {
            autoSave.SetValue(stage, previousAutoSave);
            stage.ClearDirtiness();
            StageUtility.GoToMainStage();
            DeleteTemporaryAsset(path);
        }

        void Edit(float height)
        {
            stage.prefabContentsRoot.transform.localPosition = Vector3.up * height;
            EditorSceneManager.MarkSceneDirty(stage.scene);
        }

        float GetSavedHeight() => AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.localPosition.y;
    }

    static void CreateTemporaryPrefab(string path)
    {
        var root = new GameObject(Path.GetFileNameWithoutExtension(path));
        PrefabUtility.SaveAsPrefabAsset(root, path);
        UnityEngine.Object.DestroyImmediate(root);
    }

    [Test]
    public void DiscardScenes_RetryLeavesNewerEditsAlone()
    {
        var path = ConduitTestAssets.GetTemporaryPath("UnitTests", $"RetryDiscard_{Guid.NewGuid():N}.unity");
        var active = SceneManager.GetActiveScene();
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        try
        {
            Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
            EditorSceneManager.MarkSceneDirty(scene);
            var message = BridgeMessage.CreateCommand("discard", new() { command_type = BridgeCommandTypes.DiscardScenes, target = path });
            BridgeCommandResult? reply = null;
            var scheduler = new CommandScheduler((_, _, _) => Task.FromResult(true),
                (_, _, result, _) => { reply = result; return Task.FromResult(true); },
                (_, _) => throw new NotSupportedException(), _ => true);

            SendDiscard(1);
            var reloaded = SceneManager.GetSceneByPath(path);
            Assert.That(reloaded.isDirty, Is.False);
            SceneManager.SetActiveScene(reloaded);
            var newerEdit = new GameObject("unsaved edit");
            EditorSceneManager.MarkSceneDirty(reloaded);

            SendDiscard(2);
            Assert.That(newerEdit != null && reloaded.isDirty, Is.True);

            void SendDiscard(int client)
            {
                reply = null;
                scheduler.EnqueueIncomingCommand(client, message);
                scheduler.Pump();
                scheduler.Pump(); // process the delivery confirmation before the retry
                Assert.That(reply?.outcome, Is.EqualTo(ToolOutcome.Success));
            }
        }
        finally
        {
            SceneManager.SetActiveScene(active);
            var open = SceneManager.GetSceneByPath(path);
            if (open.isLoaded)
                EditorSceneManager.CloseScene(open, true);
            DeleteTemporaryAsset(path);
        }
    }

    [Test]
    public void DiscardScenes_ReloadsDirtySceneWithoutSaving()
    {
        var main = SceneManager.GetActiveScene();
        var path = ConduitTestAssets.GetTemporaryPath("UnitTests", $"Discard_{Guid.NewGuid():N}.unity");
        var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        try
        {
            Assert.That(EditorSceneManager.SaveScene(other, path), Is.True);
            foreach (var scene in new[] { main, other })
            {
                SceneManager.MoveGameObjectToScene(new GameObject("ConduitDiscardScenesTemp"), scene);
                EditorSceneManager.MarkSceneDirty(scene);
            }

            var result = ConduitSceneCommandUtility.DiscardScenes(null);

            Assert.That(GameObject.Find("ConduitDiscardScenesTemp"), Is.Null);
            Assert.That(result, Does.Contain("- " + SceneAsset).And.Contain("- " + path));
            Assert.That(ConduitSceneCommandUtility.GetDirtySceneDescriptions(), Is.Empty);
        }
        finally
        {
            var reloaded = SceneManager.GetSceneByPath(path);
            if (reloaded.isLoaded)
                EditorSceneManager.CloseScene(reloaded, true);
            DeleteTemporaryAsset(path);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void DiscardScenes_TargetLeavesOtherSceneDirtyAndInPlace(bool targetActive)
    {
        var main = SceneManager.GetActiveScene();
        var path = ConduitTestAssets.GetTemporaryPath("UnitTests", $"Keep_{Guid.NewGuid():N}.unity");
        var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        try
        {
            Assert.That(EditorSceneManager.SaveScene(other, path), Is.True);
            var activePath = targetActive ? main.path : other.path;
            SceneManager.SetActiveScene(targetActive ? main : other);
            var keep = new GameObject("KeepUnsaved");
            SceneManager.MoveGameObjectToScene(keep, other);
            SceneManager.MoveGameObjectToScene(new GameObject("DiscardUnsaved"), main);
            EditorSceneManager.MarkSceneDirty(main);
            EditorSceneManager.MarkSceneDirty(other);

            ConduitSceneCommandUtility.DiscardScenes(main.path);

            Assert.That(SceneManager.GetSceneAt(0).path, Is.EqualTo(SceneAsset));
            Assert.That(SceneManager.GetSceneAt(1).path, Is.EqualTo(path));
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(activePath));
            Assert.That(SceneManager.GetSceneAt(0).isDirty, Is.False);
            Assert.That(GameObject.Find("DiscardUnsaved"), Is.Null);
            Assert.That(other.isDirty && keep != null && keep.scene == other, Is.True);
        }
        finally
        {
            EditorSceneManager.CloseScene(SceneManager.GetSceneByPath(path), true);
            DeleteTemporaryAsset(path);
        }
    }

    [Test]
    public void DiscardScenes_LastLoadedSceneKeepsUnloadedSlots()
    {
        var main = SceneManager.GetActiveScene();
        var path = ConduitTestAssets.GetTemporaryPath("UnitTests", $"Unloaded_{Guid.NewGuid():N}.unity");
        var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        try
        {
            Assert.That(EditorSceneManager.SaveScene(other, path), Is.True);
            Assert.That(EditorSceneManager.CloseScene(other, false), Is.True);
            EditorSceneManager.MarkSceneDirty(main);
            ConduitSceneCommandUtility.DiscardScenes(main.path);

            var setup = EditorSceneManager.GetSceneManagerSetup();
            Assert.That(setup.Select(s => s.path), Is.EqualTo(new[] { SceneAsset, path }));
            Assert.That(setup[0].isActive && !setup[1].isLoaded, Is.True);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }
        finally
        {
            EditorSceneManager.CloseScene(SceneManager.GetSceneByPath(path), true);
            DeleteTemporaryAsset(path);
        }
    }

    [Test]
    public void DiscardScenes_SpecifiedSoleActiveSceneRetainsItsPathInTheResult()
    {
        EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

        var result = ConduitSceneCommandUtility.DiscardScenes(SceneAsset);

        Assert.That(result, Is.EqualTo($"Discarded scene changes: {SceneAsset}"));
    }
}
