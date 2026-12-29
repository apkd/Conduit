#nullable enable

using System;
using System.Linq;
using Conduit;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

#if UNITY_7000_0_OR_NEWER
[Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
public sealed class ProjectSettingsToolTests
{
    static string? emptyValue = "initial";
    static string alphaValue = "alpha";
    static string alphabetValue = "alphabet";

    [SetUp]
    public void SetUp()
    {
        emptyValue = "initial";
        alphaValue = "alpha";
        alphabetValue = "alphabet";
        OperationPersistence.ClearActiveOperation();
    }

    [TearDown]
    public void TearDown() => OperationPersistence.ClearActiveOperation();

    [TestCase("BuildTargetGraphicsAPIs", "build_target_graphics_apis")]
    [TestCase("GUIDsList", "guids_list")]
    [TestCase("HTTPServer", "http_server")]
    public void Canonicalize_KeepsAcronymsTogether(string name, string expected)
        => Assert.That(ProjectSettingKey.Canonicalize(name), Is.EqualTo(expected));

    [TestCase("TestProjectSettings.EmptyValue")]
    [TestCase("test project settings empty value")]
    [TestCase("testprojectsettingsemptyvalue")]
    public void Get_MatchesCaseAndSeparatorVariants(string key)
    {
        string result = Execute("get", key);

        Assert.That(result, Is.EqualTo("test_project_settings.empty_value = initial"));
    }

    [Test]
    public void Set_WritesAnEmptyString()
    {
        string result = Execute("set", "test_project_settings.empty_value", string.Empty);

        Assert.That(emptyValue, Is.EqualTo(string.Empty));
        Assert.That(result, Is.EqualTo("Set test_project_settings.empty_value: initial -> \"\""));
    }

    [Test]
    public void Set_UsesNullForClearingAndJsonQuotesForTheLiteralNullString()
    {
        string cleared = Execute("set", "test_project_settings.empty_value");
        Assert.That(emptyValue, Is.Null);
        Assert.That(cleared, Is.EqualTo("Set test_project_settings.empty_value: initial -> null"));

        OperationPersistence.ClearActiveOperation();
        string literal = Execute("set", "test_project_settings.empty_value", "\"null\"");
        Assert.That(emptyValue, Is.EqualTo("null"));
        Assert.That(literal, Is.EqualTo("Set test_project_settings.empty_value: null -> \"null\""));
    }

    [Test]
    public void AmbiguousGetShowsValuesAndAmbiguousSetDoesNotChangeAnything()
    {
        string read = Execute("get", "test_project_settings.alph");
        Assert.That(read, Does.StartWith("Found 2 project settings"));
        Assert.That(read, Does.Contain("test_project_settings.alpha = alpha"));
        Assert.That(read, Does.Contain("test_project_settings.alphabet = alphabet"));

        var write = Assert.Throws<ToolInputException>(() => Execute("set", "test_project_settings.alph", "changed"));
        Assert.That(write!.Message, Does.StartWith("Cannot set `test_project_settings.alph` because it matches 2"));
        Assert.That(alphaValue, Is.EqualTo("alpha"));
        Assert.That(alphabetValue, Is.EqualTo("alphabet"));
    }

    [Test]
    public void DuplicateCanonicalKeyFailsWhenAccessed()
    {
        Assert.Throws<InvalidOperationException>(
            () => Execute("get", "test_project_settings.duplicate")
        );
        var exception = Assert.Throws<InvalidOperationException>(
            () => Execute("set", "test_project_settings.duplicate", "changed")
        );

        Assert.That(exception!.Message, Does.Contain("registered 2 times"));
    }

    [Test]
    public void ReadOnlySettingRejectsSet()
    {
        var exception = Assert.Throws<ToolInputException>(
            () => Execute(
                "set",
                "test_project_settings.read_only",
                "changed"
            )
        );

        Assert.That(exception!.Message, Does.Contain("read-only"));
    }

    [Test]
    public void EmptyGetListsOnlyTopLevelGroups()
    {
        var registry = CreateListingRegistry();

        string result = Execute(registry, "get", string.Empty);

        Assert.That(
            result,
            Is.EqualTo("Found 2 project settings groups:\nlarge_group\nother_group")
        );
    }

    [Test]
    public void ExactGroupGetListsEverySettingWithoutARowLimit()
    {
        var registry = CreateListingRegistry();

        string result = Execute(registry, "get", "largegroup");

        Assert.That(result, Does.StartWith("Found 40 project settings in `large_group`:"));
        Assert.That(result, Does.Not.Contain("showing 32"));
        Assert.That(result.Split('\n'), Has.Length.EqualTo(41));
        Assert.That(result, Does.Contain("large_group.setting_39 = 39"));
    }

    [Test]
    public void PartialResultsRemainCappedAtThirtyTwoEntries()
    {
        var registry = CreateListingRegistry();

        string read = Execute(registry, "get", "large");
        Assert.That(read, Does.Contain("(showing 32):"));
        Assert.That(read.Split('\n'), Has.Length.EqualTo(33));

        string write = Assert.Throws<ToolInputException>(() => Execute(registry, "set", "large", "true"))!.Message;
        Assert.That(write, Does.Contain("Use a more specific key (showing 32):"));
        Assert.That(write.Split('\n'), Has.Length.EqualTo(33));
    }

    [Test]
    public void MatcherCombinesTokenAndSeparatorFreeMatches()
    {
        var registry = new ProjectSettingsRegistry();
        registry.Add("quality_settings.quality_levels.pc.async_asset_upload.time_slice", () => 2);
        registry.Add("graphics_settings.log_shader_compilation", () => false);
        registry.Add("foo_settings.bar_value", () => 1);
        registry.Add("other.foobar_option", () => 2);

        Assert.That(
            ProjectSettingKey.Canonicalize("HDRPDefaultSettings"),
            Is.EqualTo("hdrp_default_settings")
        );
        Assert.That(
            ProjectSettingMatcher.Match(
                    registry.Settings,
                    "QUALITYSettings.QualityLevels.PC.AsyncAssetUpload.TimeSlice"
                )
                .Single().Key,
            Is.EqualTo("quality_settings.quality_levels.pc.async_asset_upload.time_slice")
        );
        Assert.That(
            ProjectSettingMatcher.Match(registry.Settings, "qual pc async time").Single().Key,
            Is.EqualTo("quality_settings.quality_levels.pc.async_asset_upload.time_slice")
        );
        Assert.That(
            ProjectSettingMatcher.Match(
                    registry.Settings,
                    "graphics settings log shader compilation"
                )
                .Single().Key,
            Is.EqualTo("graphics_settings.log_shader_compilation")
        );
        Assert.That(
            ProjectSettingMatcher.Match(registry.Settings, "Foo Bar")
                .Select(setting => setting.Key),
            Is.EqualTo(new[] { "foo_settings.bar_value", "other.foobar_option" })
        );
    }

    [Test]
    public void PersistencePreservesOperationEmptyValueAndPreviousValue()
    {
        OperationPersistence.SaveActiveOperation(
            new PendingOperationState
            {
                RequestID = "project-settings-persistence",
                CommandType = BridgeCommandTypes.ProjectSettings,
                Target = "test_project_settings.empty_value",
                Snippet = string.Empty,
                Args = new[] { "set" },
                ProjectSettingPrevious = "before",
            },
            BridgeCommandKind.ProjectSettings
        );

        var restored = OperationPersistence.RestoreActiveOperation();
        Assert.That(restored, Is.Not.Null);
        Assert.That(restored!.Snippet, Is.EqualTo(string.Empty));
        Assert.That(restored.Args, Is.EqualTo(new[] { "set" }));
        Assert.That(restored.ProjectSettingPrevious, Is.EqualTo("before"));
        Assert.That(restored.IsRestored, Is.True);
    }

    [Test]
    public void GetReadsAGroupAloneLikeAmongAllGroups()
    {
        var all = ProjectSettingsRegistry.Build();
        Assert.That(all.TopLevelGroups, Is.Not.Empty);
        foreach (var group in all.TopLevelGroups)
            Assert.That(Read(ProjectSettingsRegistry.Build(group), group), Is.EqualTo(Read(all, group)), group);

        // a fixture group registers one key twice
        static string Read(ProjectSettingsRegistry registry, string group)
        {
            try
            {
                return Execute(registry, "get", group);
            }
            catch (InvalidOperationException exception)
            {
                return exception.Message;
            }
        }
    }

    [Test]
    public void GetFindsASettingWithoutItsGroup()
    {
        var result = ProjectSettingsTool.Execute(
            new PendingOperationState
            {
                RequestID = "project-settings-search",
                CommandType = BridgeCommandTypes.ProjectSettings,
                Target = "log shader compilation",
                Args = new[] { "get" },
            }
        );

        Assert.That(result, Does.Contain("graphics_settings.log_shader_compilation"));
    }

    [Test]
    public void RestoredSetConfirmsTheAppliedValueWithoutReplayingIt()
    {
        alphaValue = "already_changed";

        string result = ProjectSettingsTool.Execute(
            new PendingOperationState
            {
                RequestID = "restored-project-settings",
                CommandType = BridgeCommandTypes.ProjectSettings,
                Target = "test_project_settings.alpha",
                Snippet = "replayed_value",
                Args = new[] { "set" },
                ProjectSettingPrevious = "alpha",
                IsRestored = true,
            }
        );

        Assert.That(alphaValue, Is.EqualTo("already_changed"));
        Assert.That(
            result,
            Is.EqualTo("Set test_project_settings.alpha: alpha -> already_changed")
        );
    }

    [Test]
    public void BridgePreservesOperationAndExplicitEmptyValue()
    {
        var message = BridgeMessage.CreateCommand(
            "project-settings-wire",
            new()
            {
                CommandType = BridgeCommandTypes.ProjectSettings,
                Target = "test_project_settings.empty_value",
                Snippet = string.Empty,
                Args = new[] { "set" },
            }
        );

        var command = BridgeProtocol.Deserialize(BridgeProtocol.Serialize(message))!.command!;

        Assert.That(command.snippet, Is.EqualTo(string.Empty));
        Assert.That(command.args, Is.EqualTo(new[] { "set" }));
    }

    [Test]
    public void CatalogIncludesStableCoreAndProceduralSettings()
    {
        var settings = ProjectSettingsRegistry.Build().Settings;
        var keys = settings.Select(setting => setting.Key).ToHashSet();
        var productGuidSettings = settings
            .Where(setting => setting.Key.StartsWith(
                "player_settings.product_guid",
                StringComparison.Ordinal
            ))
            .ToArray();
        bool ContainsPrefix(string prefix)
            => keys.Any(key => key.StartsWith(prefix, StringComparison.Ordinal));

        Assert.That(keys, Does.Contain("graphics_settings.log_shader_compilation"));
        Assert.That(ContainsPrefix("player_settings.platforms.android."), Is.True);
        Assert.That(
            keys.Any(key => key.StartsWith("quality_settings.quality_levels.", StringComparison.Ordinal)
                            && key.EndsWith(".async_asset_upload.time_slice", StringComparison.Ordinal)),
            Is.True
        );
        Assert.That(keys, Does.Contain("quality_settings.platforms.standalone.default_level"));
        Assert.That(keys, Does.Contain("build_settings.active_platform"));
        Assert.That(productGuidSettings, Is.Not.Empty);
        Assert.That(
            productGuidSettings.All(
                setting => setting.Operations == ProjectSettingOperations.None
            ),
            Is.True
        );
        Assert.That(keys, Does.Contain("conduit_settings.platforms.standalone.enable_in_development_mode"));
    }

    [Test]
    public void WritesPersistTheSettingWithoutSavingOtherAssets()
    {
        string tag = "Conduit_" + Guid.NewGuid().ToString("N");
        string assetPath = ConduitTestAssets.GetTemporaryPath("UnitTests", $"Unsaved_{Guid.NewGuid():N}.asset");
        var asset = ScriptableObject.CreateInstance<ProjectSettingsArrayFixture>();
        try
        {
            UnityEditor.AssetDatabase.CreateAsset(asset, assetPath);
            UnityEditor.EditorUtility.SetDirty(asset);

            Execute("add_element", "tag_manager.tags", tag);

            Assert.That(System.IO.File.ReadAllText("ProjectSettings/TagManager.asset"), Does.Contain(tag));
            Assert.That(UnityEditor.EditorUtility.IsDirty(asset), Is.True);
        }
        finally
        {
            UnityEditorInternal.InternalEditorUtility.RemoveTag(tag);
            SelectiveAssetSave.SaveProjectSettings();
            ConduitTestAssets.CleanupTemporaryRoot();
        }
    }

    [Test]
    public void AddedSortingLayerCanBeAssignedToARenderer()
    {
        string name = "Conduit_" + Guid.NewGuid().ToString("N");
        var go = new GameObject("Sorting layer probe", typeof(SpriteRenderer));
        try
        {
            Execute("add_element", "tag_manager.sorting_layers", $"{{\"name\":\"{name}\"}}");
            var renderer = go.GetComponent<SpriteRenderer>();
            renderer.sortingLayerName = name;
            Assert.That(renderer.sortingLayerName, Is.EqualTo(name));
            Assert.That(renderer.sortingLayerID, Is.Not.Zero);
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(go);
            using var manager = new UnityEditor.SerializedObject(UnityEditor.AssetDatabase.LoadMainAssetAtPath("ProjectSettings/TagManager.asset"));
            var layers = manager.FindProperty("m_SortingLayers");
            for (int i = 0; i < layers.arraySize; i++)
                if (layers.GetArrayElementAtIndex(i).FindPropertyRelative("name").stringValue == name)
                {
                    layers.DeleteArrayElementAtIndex(i);
                    manager.ApplyModifiedPropertiesWithoutUndo();
                    UnityEditor.AssetDatabase.SaveAssets();
                    break;
                }
        }
    }

    [Test]
    public void ReplacingAnObjectReferenceUsesTheDeclaredSlotType()
    {
        var target = ScriptableObject.CreateInstance<ProjectSettingsArrayFixture>();
        try
        {
            var material = UnityEditor.AssetDatabase.LoadAssetAtPath<Material>(
                "Packages/dev.tryfinally.conduit/Tests/EditMode/TestAssets/JsonOverwriteMaterial.mat");
            target.references = new UnityEngine.Object?[] { material };
            Execute(RegisterArray(target), "set", "serialized_array.references.0", UnityEditor.AssetDatabase.GetAssetPath(material.shader));
            Assert.That(target.references[0], Is.EqualTo(material.shader));
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(target);
        }
    }

    [Test]
    public void RemovingAMiddleReferencePreservesBothNeighbors()
    {
        var target = ScriptableObject.CreateInstance<ProjectSettingsArrayFixture>();
        try
        {
            target.references = new UnityEngine.Object?[] { Texture2D.whiteTexture, Texture2D.grayTexture, Texture2D.blackTexture };
            Execute(RegisterArray(target), "remove_element", "serialized_array.references.1");
            Assert.That(target.references, Is.EqualTo(new[] { Texture2D.whiteTexture, Texture2D.blackTexture }));
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(target);
        }
    }

    [Test]
    public void RemovingANamedLayerPreservesItsNeighborsIndex()
    {
        var target = ScriptableObject.CreateInstance<ProjectSettingsArrayFixture>();
        try
        {
            var registry = new ProjectSettingsRegistry();
            SerializedProjectSettingsProvider.RegisterObject(registry, "tag_manager", target, static () => { });
            var result = Execute(registry, "remove_element", "tag_manager.layers.0");
            Assert.That(result, Is.EqualTo("Cleared tag_manager.layers.0: Collectibles"));
            Assert.That(target.layers, Is.EqualTo(new[] { string.Empty, "NPCs" }));
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(target);
        }
    }

    [Test]
    public void IntegerSerializedEnumsUseTheirNames()
    {
        Assert.That(
            Execute("get", "editor_settings.enter_play_mode_options"),
            Is.EqualTo($"editor_settings.enter_play_mode_options = {EditorSettings.enterPlayModeOptions}")
        );

        var error = Assert.Throws<ToolInputException>(
            () => Execute("set", "editor_settings.enter_play_mode_options", "DisableDomainReload | Nope")
        );
        Assert.That(error!.Message, Does.Contain(nameof(EnterPlayModeOptions.DisableSceneReload)));
    }

    [TestCase("build_settings.scenes.0", "{\"enabled\":false}")]
    [TestCase("build_settings.scenes.0", "{\"path\":\"Assets/AlsoMissing.unity\",\"enabled\":false}")]
    [TestCase("build_settings.scenes.0.path", "\"\"")]
    public void InvalidBuildSceneLeavesTheEntryAlone(string key, string value)
    {
        var previous = EditorBuildSettings.scenes;
        try
        {
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene("Assets/Missing.unity", true) };
            Assert.Throws<ToolInputException>(() => Execute("set", key, value));
            var scene = EditorBuildSettings.scenes.Single();
            Assert.That((scene.path, scene.enabled), Is.EqualTo(("Assets/Missing.unity", true)));
        }
        finally
        {
            EditorBuildSettings.scenes = previous;
        }
    }

    [Test]
    public void OnlyFlagsAcceptACombinationOfNames()
    {
        Assert.That(
            ProjectSettingValueCodec.Parse("Default|Static", typeof(System.Reflection.BindingFlags)),
            Is.EqualTo(System.Reflection.BindingFlags.Static)
        );
        Assert.That(ProjectSettingValueCodec.Parse("linear", typeof(ColorSpace)), Is.EqualTo(ColorSpace.Linear));
        foreach (var invalid in new[] { "Gamma|Linear", "Gamma, Linear", "1000" })
            Assert.Throws<ToolInputException>(() => ProjectSettingValueCodec.Parse(invalid, typeof(ColorSpace)));
    }

    [Test]
    public void WriteThatUnityRejectsIsAnError()
    {
        var renamed = Assert.Throws<ToolInputException>(() => Execute("set", "tag_manager.layers.0", "Renamed"));
        Assert.That(renamed!.Message, Does.Contain("still Default"));
        Assert.Throws<ToolInputException>(() => Execute("remove_element", "tag_manager.layers.4"));
        Assert.That(LayerMask.LayerToName(0), Is.EqualTo("Default"));
        Assert.That(LayerMask.LayerToName(4), Is.EqualTo("Water"));
    }

    [Test]
    public void FixedTimestepIsSetInSecondsAndReportsUnitysMinimum()
    {
        const string key = "time_settings.fixed_timestep";
        var previous = Execute("get", key).Split(" = ")[1];
        try
        {
            Assert.That(Execute("set", key, "0.01"), Does.Not.Contain("adjusted"));
            Assert.That(Time.fixedDeltaTime, Is.EqualTo(0.01f).Within(1e-6f));
            Assert.That(Execute("set", key, "0"), Does.Contain("adjusted"));
            Assert.That(Time.fixedDeltaTime, Is.GreaterThan(0));
        }
        finally
        {
            Execute("set", key, previous);
        }
    }

    [Test]
    public void ScenesThatOthersAddedHaveKeysRightAway()
    {
        var previous = EditorBuildSettings.scenes;
        try
        {
            EditorBuildSettings.scenes = Array.Empty<EditorBuildSettingsScene>();
            Execute("get", "build_settings.scenes");
            EditorBuildSettings.scenes = Enumerable.Range(0, 11).Select(index => new EditorBuildSettingsScene($"Assets/Missing{index}.unity", true)).ToArray();

            Execute("set", "build_settings.scenes.10.enabled", "false");
            Assert.That(EditorBuildSettings.scenes[10].enabled, Is.False);
            var listed = Execute("get", "build_settings.scenes.enabled");
            Assert.That(listed.IndexOf("scenes.2.", StringComparison.Ordinal), Is.LessThan(listed.IndexOf("scenes.10.", StringComparison.Ordinal)));
        }
        finally
        {
            EditorBuildSettings.scenes = previous;
        }
    }

    [Test]
    public void PartialValueChangesOnlyTheNamedFields()
    {
        var target = ScriptableObject.CreateInstance<ProjectSettingsArrayFixture>();
        try
        {
            Execute(RegisterArray(target), "set", "serialized_array.tint", "{\"r\":1}");
            Assert.That(target.tint, Is.EqualTo(new Color(1f, 0.5f, 0.75f, 1f)));
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(target);
        }
    }

    [Test]
    public void CollectionOperationsAddAndRemoveSerializedElements()
    {
        var target = ScriptableObject.CreateInstance<ProjectSettingsArrayFixture>();
        try
        {
            var initial = RegisterArray(target);
            var append = initial.Settings.Single(setting => setting.Key == "serialized_array.values.1");
            Assert.That(append.Operations, Is.EqualTo(ProjectSettingOperations.AddElement));

            string added = Execute(initial, "add_element", "serialized array values", "2");
            Assert.That(added, Is.EqualTo("Added serialized_array.values.1: <absent> -> 2"));

            var afterAdd = RegisterArray(target);
            var element = afterAdd.Settings.Single(setting => setting.Key == "serialized_array.values.1");
            Assert.That(element.Read(), Is.EqualTo("2"));
            Assert.That(
                element.Operations,
                Is.EqualTo(ProjectSettingOperations.Set | ProjectSettingOperations.RemoveElement)
            );

            OperationPersistence.ClearActiveOperation();
            Assert.Throws<ToolInputException>(
                () => Execute(afterAdd, "set", "serialized_array.values.1")
            );
            Assert.That(
                RegisterArray(target).Settings
                    .Single(setting => setting.Key == "serialized_array.values.1")
                    .Read(),
                Is.EqualTo("2")
            );

            OperationPersistence.ClearActiveOperation();
            string removed = Execute(afterAdd, "remove_element", "serialized array values 1");
            Assert.That(removed, Is.EqualTo("Removed serialized_array.values.1: 2 -> <removed>"));

            var afterRemove = RegisterArray(target);
            Assert.That(
                afterRemove.Settings.Single(setting => setting.Key == "serialized_array.values.1").Read(),
                Is.EqualTo("<append>")
            );

            OperationPersistence.ClearActiveOperation();
            string addedNull = Execute(afterRemove, "add_element", "serialized_array.references");
            Assert.That(
                addedNull,
                Is.EqualTo("Added serialized_array.references.0: <absent> -> null")
            );
            Assert.That(
                RegisterArray(target).Settings
                    .Single(setting => setting.Key == "serialized_array.references.count")
                    .Read(),
                Is.EqualTo("1")
            );
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(target);
        }
    }

    [ConduitProjectSettingsProvider]
    static void Register(ProjectSettingsRegistry registry)
    {
        registry.Add<string?>("test_project_settings.empty_value", () => emptyValue, value => emptyValue = value);
        registry.Add("test_project_settings.alpha", () => alphaValue, value => alphaValue = value);
        registry.Add("test_project_settings.alphabet", () => alphabetValue, value => alphabetValue = value);
        registry.Add("test_project_settings.read_only", () => "identity");
        registry.Add("test_project_settings.duplicate", () => "first", _ => { });
        registry.Add("test_project_settings.duplicate", () => "second", _ => { });
    }

    static ProjectSettingsRegistry CreateListingRegistry()
    {
        var registry = new ProjectSettingsRegistry();
        for (int index = 0; index < 40; ++index)
        {
            int value = index;
            registry.Add($"large_group.setting_{index:00}", () => value, _ => { });
        }
        registry.Add("other_group.value", () => true);
        return registry;
    }

    static ProjectSettingsRegistry RegisterArray(ProjectSettingsArrayFixture target)
    {
        var registry = new ProjectSettingsRegistry();
        SerializedProjectSettingsProvider.RegisterObject(
            registry,
            "serialized_array",
            target,
            static () => { }
        );
        return registry;
    }

    static string Execute(string operation, string key, string? value = null)
        => Execute(ProjectSettingsRegistry.Build(), operation, key, value);

    static string Execute(
        ProjectSettingsRegistry registry,
        string operation,
        string key,
        string? value = null)
        => ProjectSettingsTool.Execute(
            new PendingOperationState
            {
                RequestID = "project-settings-test",
                CommandType = BridgeCommandTypes.ProjectSettings,
                Target = key,
                Snippet = value,
                Args = new[] { operation },
            },
            registry
        );
}
