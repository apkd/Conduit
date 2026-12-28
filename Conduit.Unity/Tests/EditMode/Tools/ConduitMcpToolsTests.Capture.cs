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
    [Test]
    public void RecordingControls_CanReleaseASuspendedSnippet()
    {
        var schedule = new EditorCommandSchedule();
        var waiter = new PendingOperationState { Kind = BridgeCommandKind.ExecuteCode, IsAcknowledged = true };
        var stop = new PendingOperationState
        {
            Kind = ConduitToolRunner.ParseIncomingCommand(BridgeCommandTypes.RecordSession),
            IsAcknowledged = true,
        };
        schedule.Enqueue(waiter);
        schedule.Enqueue(stop);
        Assert.That(schedule.StartNext(), Is.SameAs(waiter));
        Assert.That(schedule.StartNext(), Is.SameAs(stop));
    }

    [Test]
    public void RecordSettings_LimitOnlyOpenEndedMoviesOfAgents()
    {
        var settings = RecordSettings.Parse(new[]
        {
            "target=game_view", "adjust_delta_time=true", "frame_rate=60",
            "resolution_scale=1", "format=auto", "crf=23",
        });
        Assert.That(settings.FrameCount, Is.Null);
        Assert.That(settings.LimitOpenEnded(), Is.Not.Null);
        Assert.That(settings.FrameCount, Is.Positive);

        var longRun = new RecordSettings("game_view", 6650, true, 60, 1, "x264", 23);
        Assert.That(longRun.LimitOpenEnded(), Is.Null);
        Assert.That(longRun.FrameCount, Is.EqualTo(6650L * 60));
    }

    [Test]
    public void RecordSettings_FollowTheEditorModeByDefault()
    {
        var settings = new RecordSettings("game_view", 2, null, 60, 1, "gif", 23);
        Assert.That(settings.AdjustDeltaTime, Is.EqualTo(EditorApplication.isPlaying));
    }

    [TestCase("webm", true)]
    [TestCase("gif", true)]
    [TestCase("x264", false)]
    public void RecordSettings_RequireDurationOutsideFixedStepMp4(string format, bool adjusted)
        => Assert.Throws<ToolInputException>(
            () => new RecordSettings("game_view", null, adjusted, 60, 1, format, 23));

    [Test]
    public void RecordingStatus_ReloadRetainsOutputTimeWithoutCountingSkippedFrames()
    {
        var result = new RecordingStatus
        {
            Id = Guid.NewGuid().ToString("N"), State = RecordingState.Completed,
            Path = "Library/Recordings/1.mp4", FrameRate = 60,
            RecordedFrames = 90, SkippedFrames = 5000,
        };
        var restored = JsonUtility.FromJson<RecordingStatus>(JsonUtility.ToJson(result));
        Assert.That(restored.Id, Is.EqualTo(result.Id));
        Assert.That(restored.State, Is.EqualTo(result.State));
        Assert.That(restored.Path, Is.EqualTo(result.Path));
        Assert.That(restored.OutputSeconds, Is.EqualTo(1.5));
        Assert.That(restored.SkippedFrames, Is.EqualTo(result.SkippedFrames));
    }

    [Test]
    public void Screenshot_ModuleUnavailableDiagnosticListsOnlyMissingModules()
    {
        Assert.That(
            ScreenshotTool.BuildModuleUnavailableDiagnostic(false, false),
            Is.EqualTo(
                "`screenshot` needs the Unity modules `com.unity.modules.imageconversion` and " +
                "`com.unity.modules.screencapture`, which are not enabled in this project. " +
                "Ask the user for permission to enable them."
            )
        );
        Assert.That(
            ScreenshotTool.BuildModuleUnavailableDiagnostic(false, true),
            Is.EqualTo(
                "`screenshot` needs the Unity module `com.unity.modules.imageconversion`, which is not enabled in this project. " +
                "Ask the user for permission to enable it."
            )
        );
        Assert.That(
            ScreenshotTool.BuildModuleUnavailableDiagnostic(true, false),
            Is.EqualTo(
                "`screenshot` needs the Unity module `com.unity.modules.screencapture`, which is not enabled in this project. " +
                "Ask the user for permission to enable it."
            )
        );
    }

    [Test]
    public void Screenshot_OutputPathsUseShortSequentialFileNames()
    {
        var projectPath = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        var screenshotDirectoryPath = Path.Combine(projectPath, "Temp", "screenshot");
        Directory.CreateDirectory(screenshotDirectoryPath);

        foreach (var existingPath in Directory.EnumerateFiles(screenshotDirectoryPath, "Test_Path_*.jpg"))
            File.Delete(existingPath);

        var first = ScreenshotTool.AllocateOutputPath(projectPath, "Test Path");
        var firstPrefix = first.Prefix;
        var firstRelativePath = first.RelativePath;
        var firstAbsolutePath = first.AbsolutePath;

        Assert.That(firstPrefix, Is.EqualTo("Test_Path"));
        Assert.That(firstRelativePath, Is.EqualTo("Temp/screenshot/Test_Path_1.jpg"));
        File.WriteAllBytes(firstAbsolutePath, new byte[] { 1 });

        try
        {
            var second = ScreenshotTool.AllocateOutputPath(projectPath, "Test Path");
            var secondRelativePath = second.RelativePath;
            Assert.That(secondRelativePath, Is.EqualTo("Temp/screenshot/Test_Path_2.jpg"));
        }
        finally
        {
            if (File.Exists(firstAbsolutePath))
                File.Delete(firstAbsolutePath);
        }
    }

    [Test]
    public void RecordSettings_ParseAndRoundDurationUpToAWholeFrame()
    {
        var settings = RecordSettings.Parse(
            new[]
            {
                "target= game_view ",
                "duration_seconds=1.01",
                "adjust_delta_time=true",
                "frame_rate=60",
                "resolution_scale=0.5",
                "format=x265",
                "crf=19",
            }
        );

        Assert.That(settings.Target, Is.EqualTo("game_view"));
        Assert.That(settings.FrameCount, Is.EqualTo(61));
        Assert.That(settings.AdjustDeltaTime, Is.True);
        Assert.That(settings.ResolutionScale, Is.EqualTo(0.5f));
        Assert.That(settings.Format, Is.EqualTo("x265"));
        Assert.That(settings.Crf, Is.EqualTo(19));
    }

    [TestCase("duration_seconds=0", "durationSeconds")]
    [TestCase("frame_rate=0", "frameRate")]
    [TestCase("resolution_scale=1.1", "resolutionScale")]
    [TestCase("format=avi", "format")]
    [TestCase("crf=64", "crf")]
    public void RecordSettings_RejectInvalidValues(string replacement, string expectedDiagnostic)
    {
        var args = new[]
        {
            "target=game_view",
            "duration_seconds=1",
            "adjust_delta_time=false",
            "frame_rate=60",
            "resolution_scale=0.5",
            "format=webm",
            "crf=23",
        };
        var key = replacement[..replacement.IndexOf('=')];
        for (var index = 0; index < args.Length; index++)
            if (args[index].StartsWith(key + "=", StringComparison.Ordinal))
                args[index] = replacement;

        var exception = Assert.Throws<ToolInputException>(
            () => RecordSettings.Parse(args)
        );
        Assert.That(exception!.Message, Does.Contain(expectedDiagnostic));
    }

    [Test]
    public void RecordOutputPaths_AreSequentialAcrossFormats()
    {
        var projectPath = Path.Combine(
            Path.GetTempPath(),
            "conduit-record-path-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            var first = RecordOutputPath.Allocate(projectPath, "auto");
            Assert.That(first.RelativePath, Is.EqualTo("Library/Recordings/0.mp4"));
            File.WriteAllBytes(first.AbsolutePath, new byte[] { 1 });

            var second = RecordOutputPath.Allocate(projectPath, "gif");
            Assert.That(second.RelativePath, Is.EqualTo("Library/Recordings/1.gif"));
            File.WriteAllBytes(second.AbsolutePath, new byte[] { 1 });
            File.WriteAllBytes(second.IntermediatePath, new byte[] { 1 });
            var foreignFile = Path.Combine(Path.GetDirectoryName(second.AbsolutePath)!, "interview.recording.mkv");
            File.WriteAllBytes(foreignFile, new byte[] { 1 });

            var third = RecordOutputPath.Allocate(projectPath, "webm");
            Assert.That(third.RelativePath, Is.EqualTo("Library/Recordings/2.webm"));
            Assert.That(File.Exists(second.IntermediatePath), Is.False);
            Assert.That(File.Exists(foreignFile), Is.True);

            // a crash can leave a playable MP4 behind
            var interrupted = RecordOutputPath.Allocate(projectPath, "auto");
            File.WriteAllBytes(interrupted.PartialPath, new byte[] { 1 });
            Assert.That(RecordOutputPath.Allocate(projectPath, "auto").RelativePath, Is.EqualTo("Library/Recordings/3.mp4"));
            Assert.That(File.Exists(interrupted.PartialPath), Is.True);

            // a crash while the GIF is created leaves only the finished video
            var unconverted = RecordOutputPath.Allocate(projectPath, "gif");
            File.WriteAllBytes(unconverted.IntermediatePath, new byte[] { 1 });
            RecordOutputPath.Allocate(projectPath, "gif");
            Assert.That(File.Exists(unconverted.IntermediatePath), Is.True);
        }
        finally
        {
            if (Directory.Exists(projectPath))
                Directory.Delete(projectPath, recursive: true);
        }
    }

    [Test]
    public async Task Screenshot_CameraCaptureCreatesImage()
    {
        var camera = Camera.main;
        Assert.That(camera, Is.Not.Null);

        if (ConduitTestEnvironment.SupportsRenderedScreenshots)
        {
            var result = await InvokeScreenshotWithoutDesktopFocusChangeAsync(
                ConduitObjectId.FormatObjectId(camera)
            );
            try
            {
                Assert.That(result, Does.Contain("Main_Camera image captured: Temp/screenshot/"));
                AssertCapturedImagesHaveVisualVariation(result);
            }
            finally
            {
                DeleteCapturedImages(result);
            }

            return;
        }

        var exception = Assert.ThrowsAsync<ToolInputException>(
            async () => await InvokeScreenshotAsync(ConduitObjectId.FormatObjectId(camera))
        );
        Assert.That(exception, Is.Not.Null);
        Assert.That(exception!.Message, Does.Contain("graphics device").Or.Contain("interactive Unity Editor window"));
    }

    [Test]
    public async Task Screenshot_SceneAssetCaptureCreatesImage()
    {
        var assetPath = ConduitTestAssets.GetTemporaryPath("UnitTests", $"ScreenshotScene_{Guid.NewGuid():N}.unity");
        CreateTemporaryScreenshotSceneAsset(assetPath);

        try
        {
            if (ConduitTestEnvironment.SupportsRenderedScreenshots)
            {
                var result = await InvokeScreenshotWithoutDesktopFocusChangeAsync(assetPath);
                try
                {
                    Assert.That(result, Does.Contain("ScreenshotScene_").And.Contain(" image captured: Temp/screenshot/"));
                    AssertCapturedImagesHaveVisualVariation(result);
                }
                finally
                {
                    DeleteCapturedImages(result);
                }
            }
            else
            {
                var exception = Assert.ThrowsAsync<ToolInputException>(async () => await InvokeScreenshotAsync(assetPath));
                Assert.That(exception, Is.Not.Null);
                Assert.That(exception!.Message, Does.Contain("graphics device").Or.Contain("interactive Unity Editor window"));
            }
        }
        finally
        {
            AssetDatabase.DeleteAsset(assetPath);
        }
    }

    [TestCase(PrimitiveType.Cube)]
    [TestCase(PrimitiveType.Quad)]
    public async Task Screenshot_GameObjectPreviewPreservesDesktopFocus(PrimitiveType primitiveType)
    {
        RequireInteractiveEditorWindows();
        var previewScene = EditorSceneManager.NewPreviewScene();
        var gameObject = GameObject.CreatePrimitive(primitiveType);
        SceneManager.MoveGameObjectToScene(gameObject, previewScene);

        try
        {
            var result = await InvokeScreenshotWithoutDesktopFocusChangeAsync(
                ConduitObjectId.FormatObjectId(gameObject)
            );
            try
            {
                AssertCapturedImagesHaveVisualVariation(result);
            }
            finally
            {
                DeleteCapturedImages(result);
            }
        }
        finally
        {
            EditorSceneManager.ClosePreviewScene(previewScene);
        }
    }

    [Test]
    public async Task Screenshot_GameObjectPreviewRunsNoProjectScripts()
    {
        RequireInteractiveEditorWindows();
        if (Type.GetType("DependentPreviewScript, Conduit.Tests.PlayMode") is not { } script)
        {
            Assert.Ignore("The Play Mode test assembly is not part of this project.");
            return;
        }

        var calls = script.Assembly.GetType("PreviewScript", throwOnError: true)!.GetField("Calls")!;
        var gameObject = GameObject.CreatePrimitive(PrimitiveType.Cube);
        try
        {
            gameObject.AddComponent(script);
            Assert.That(calls.GetValue(null), Is.GreaterThan(0));
            calls.SetValue(null, 0);
            var result = await InvokeScreenshotWithoutDesktopFocusChangeAsync(ConduitObjectId.FormatObjectId(gameObject));
            try
            {
                AssertCapturedImagesHaveVisualVariation(result);
                Assert.That(calls.GetValue(null), Is.Zero);
            }
            finally
            {
                DeleteCapturedImages(result);
            }
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(gameObject);
        }
    }

    [Test]
    public async Task Screenshot_AssetPreviewPreservesDesktopFocus()
    {
        RequireInteractiveEditorWindows();

        // the shared material fixture disables its shader's only pass, which leaves its preview blank.
        var assetPath = CreateTemporaryMaterialAsset(MaterialShaderAsset);
        try
        {
            var result = await InvokeScreenshotWithoutDesktopFocusChangeAsync(assetPath);
            try
            {
                AssertCapturedImagesHaveVisualVariation(result);
            }
            finally
            {
                DeleteCapturedImages(result);
            }
        }
        finally
        {
            DeleteTemporaryAsset(assetPath);
        }
    }

    [Test]
    public void GpuCapture_CopyRestoresActiveRenderTexture()
    {
        RequireInteractiveEditorWindows();
        var previousActive = RenderTexture.active;
        var sentinel = RenderTexture.GetTemporary(4, 4, 0);
        var source = RenderTexture.GetTemporary(4, 4, 0);
        var destination = RenderTexture.GetTemporary(4, 4, 0);
        try
        {
            RenderTexture.active = sentinel;
            GpuCapture.Copy(source, destination, flipVertically: true);
            Assert.That(RenderTexture.active, Is.SameAs(sentinel));
        }
        finally
        {
            RenderTexture.active = previousActive;
            RenderTexture.ReleaseTemporary(source);
            RenderTexture.ReleaseTemporary(destination);
            RenderTexture.ReleaseTemporary(sentinel);
        }
    }

    [Test]
    public async Task GpuReadback_ReturnsEveryRowInOrder()
    {
        RequireInteractiveEditorWindows();
        const int width = 1024;
        const int height = 1300; // needs several requests, and the last one is smaller
        var pattern = new Texture2D(width, height, TextureFormat.RGBA32, false, linear: true);
        var source = GpuCapture.CreateStagingTexture(width, height, readWrite: RenderTextureReadWrite.Linear);
        try
        {
            var expected = pattern.GetRawTextureData<uint>();
            for (var index = 0; index < expected.Length; index++)
                expected[index] = (uint)index;
            pattern.Apply(false);
            Graphics.CopyTexture(pattern, source);

            var actual = await GpuReadback.EncodeAsync(source, EditorWake.NextUpdateAsync, pixels => pixels.ToArray());
            Assert.That(MemoryMarshal.Cast<byte, uint>(actual).SequenceEqual(expected.AsReadOnlySpan()), Is.True);
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(pattern);
            UnityEngine.Object.DestroyImmediate(source);
        }
    }

    [TestCase("editor")]
    [TestCase("game_view")]
    [TestCase("scene_view")]
    public async Task Screenshot_EditorViewTargetPreservesDesktopFocus(string target)
    {
        RequireInteractiveEditorWindows();

        var result = await InvokeScreenshotWithoutDesktopFocusChangeAsync(target);
        try
        {
            Assert.That(result, Does.Contain(" image captured: Temp/screenshot/"));
            AssertCapturedImagesHaveVisualVariation(result);
        }
        finally
        {
            DeleteCapturedImages(result);
        }
    }

    [Test]
    public void Screenshot_AmbiguousQueryRequestsDisambiguation()
    {
        var result = Assert.ThrowsAsync<ToolInputException>(() => InvokeScreenshotAsync("ConduitDirtySave"))!.Message;

        Assert.That(result, Does.Contain("Multiple objects match your query."));
        Assert.That(result, Does.Contain("ConduitDirtySave"));
    }

    [Test]
    public void Screenshot_WindowTarget_NoMatchesReportsNoResults()
    {
        RequireInteractiveEditorWindows();

        var result = Assert.ThrowsAsync<ToolInputException>(() => InvokeScreenshotAsync("window:NoSuchConduitScreenshotWindow"))!.Message;

        Assert.That(result, Is.EqualTo("No matches for `window:NoSuchConduitScreenshotWindow`."));
    }

    [Test]
    public void Screenshot_WindowTarget_AmbiguousOpenWindowQueryRequestsDisambiguation()
    {
        RequireInteractiveEditorWindows();

        var alphaWindow = OpenScreenshotTestWindow<ConduitWindowMatchAlphaWindow>();
        var betaWindow = OpenScreenshotTestWindow<ConduitWindowMatchBetaWindow>();

        Assert.That(ConduitEditorWindowDocking.IsDockedInMainWindow(alphaWindow), Is.True);
        Assert.That(ConduitEditorWindowDocking.IsDockedInMainWindow(betaWindow), Is.True);

        var result = Assert.ThrowsAsync<ToolInputException>(() => InvokeScreenshotAsync("window:window match"))!.Message;

        Assert.That(result, Does.Contain("Multiple editor windows match your query."));
        Assert.That(result, Does.Contain("Conduit Window Match Alpha | EditorWindow:Conduit Window Match Alpha (ConduitWindowMatchAlphaWindow)"));
        Assert.That(result, Does.Contain("Conduit Window Match Beta | EditorWindow:Conduit Window Match Beta (ConduitWindowMatchBetaWindow)"));
    }

    [Test]
    public void Screenshot_WindowTarget_AmbiguousWindowTypeQueryRequestsDisambiguation()
    {
        RequireInteractiveEditorWindows();

        var result = Assert.ThrowsAsync<ToolInputException>(() => InvokeScreenshotAsync("window:TypeMatch"))!.Message;

        Assert.That(result, Does.Contain("Multiple editor windows match your query."));
        Assert.That(result, Does.Contain("ConduitTypeMatchAlphaWindow | EditorWindow type"));
        Assert.That(result, Does.Contain("ConduitTypeMatchBetaWindow | EditorWindow type"));
    }

    [Test]
    public async Task Screenshot_WindowTargetCapturesWithoutChangingDesktopFocus()
    {
        if (ConduitTestEnvironment.SupportsRenderedScreenshots)
        {
            var result = await InvokeScreenshotWithoutDesktopFocusChangeAsync("window:CaptureProbe");
            try
            {
                Assert.That(result, Does.Contain("Conduit_Capture_Probe image captured: Temp/screenshot/"));
                AssertCapturedImagesHaveVisualVariation(result);
            }
            finally
            {
                DeleteCapturedImages(result);
            }

            Assert.That(Resources.FindObjectsOfTypeAll<ConduitCaptureProbeWindow>(), Is.Empty);
            return;
        }

        var exception = Assert.ThrowsAsync<ToolInputException>(async () => await InvokeScreenshotAsync("window:CaptureProbe"));
        Assert.That(exception, Is.Not.Null);
        Assert.That(exception!.Message, Does.Contain("graphics device").Or.Contain("interactive Unity Editor window"));
    }

    [Test]
    public async Task Screenshot_HiddenEditorWindowRestoresSelectedTab()
    {
        RequireInteractiveEditorWindows();
        var target = OpenScreenshotTestWindow<ConduitCaptureProbeWindow>();
        var selected = OpenScreenshotTestWindow<ConduitWindowMatchAlphaWindow>();
        Assert.That(
            EditorCaptureSource.EditorWindowState.Capture().GetTabToRestore(target),
            Is.SameAs(selected)
        );

        var result = await InvokeScreenshotWithoutDesktopFocusChangeAsync("window:CaptureProbe");
        try
        {
            AssertCapturedImagesHaveVisualVariation(result);
            Assert.That(
                EditorCaptureSource.EditorWindowState.Capture().GetTabToRestore(target),
                Is.SameAs(selected)
            );
        }
        finally
        {
            DeleteCapturedImages(result);
        }
    }

    [Test]
    public async Task Screenshot_HiddenGameViewIsDrawnWithoutShowingItsTab()
    {
        RequireInteractiveEditorWindows();
        var selected = ScriptableObject.CreateInstance<ConduitVisibilityProbeWindow>();
        var camera = new GameObject("Magenta Camera") { hideFlags = HideFlags.HideAndDontSave }.AddComponent<Camera>();
        var image = new Texture2D(1, 1);
        try
        {
            ConduitEditorWindowDocking.DockAsTab(selected, ConduitGameView.FindOrOpen());
            selected.ShowTab();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.magenta;
            camera.cullingMask = 0;
            camera.depth = 100;

            var result = await InvokeScreenshotWithoutDesktopFocusChangeAsync("game_view");
            try
            {
                ImageConversion.LoadImage(image, File.ReadAllBytes(GetCapturedImagePaths(result)[0]));
                var center = image.GetPixel(image.width / 2, image.height / 2);
                Assert.That(center.r > 0.9f && center.g < 0.1f && center.b > 0.9f, Is.True, $"The image is not current: {center}");
                Assert.That(selected.WasHidden, Is.False);
            }
            finally
            {
                DeleteCapturedImages(result);
            }
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(image);
            UnityEngine.Object.DestroyImmediate(camera.gameObject);
            selected.Close();
        }
    }

    [Test]
    public async Task Recording_WindowCaptureFollowsItsHostButRejectsAnotherTab()
    {
        RequireInteractiveEditorWindows();
        var target = OpenScreenshotTestWindow<ConduitCaptureProbeWindow>();
        try
        {
            target.ShowTab();
            ExpectStaleFallbackWindowErrorsOnLayoutChange();
            target.maximized = true;
            await EditorCaptureSource.WaitForNextEditorUpdateAsync();
            using var source = await EditorCaptureSource.CreateAsync("window:CaptureProbe");
            target.maximized = false;
            await EditorCaptureSource.WaitForNextEditorUpdateAsync();
            var texture = RenderTexture.GetTemporary(source.Width, source.Height);
            var other = ScriptableObject.CreateInstance<ConduitWindowMatchAlphaWindow>();
            try
            {
                Assert.That(source.TryCapture(texture, out var diagnostic), Is.True, diagnostic);
                ConduitEditorWindowDocking.DockAsTab(other, target);
                other.ShowTab();
                Assert.That(source.TryCapture(texture, out _), Is.False);
            }
            finally
            {
                RenderTexture.ReleaseTemporary(texture);
                other.Close();
            }
        }
        finally
        {
            target.maximized = false;
            target.Close();
        }
    }

    [Test]
    public async Task Screenshot_HiddenEditorTargetRejectsMaximizedLayoutWithoutChangingIt()
    {
        RequireInteractiveEditorWindows();
        var maximized = OpenScreenshotTestWindow<ConduitCaptureProbeWindow>();
        ExpectStaleFallbackWindowErrorsOnLayoutChange();
        maximized.maximized = true;
        await EditorCaptureSource.WaitForNextEditorUpdateAsync();

        try
        {
            var previouslyFocusedWindow = EditorWindow.focusedWindow;
            var wasApplicationActive = UnityEditorInternal.InternalEditorUtility.isApplicationActive;
            var exception = Assert.ThrowsAsync<ToolInputException>(
                async () => await InvokeScreenshotAsync("game_view")
            );

            Assert.That(exception, Is.Not.Null);
            Assert.That(exception!.Message, Does.Contain("maximized").And.Contain("Restore the Editor layout"));
            Assert.That(maximized.maximized, Is.True);
            Assert.That(EditorWindow.focusedWindow, Is.SameAs(previouslyFocusedWindow));
            Assert.That(
                UnityEditorInternal.InternalEditorUtility.isApplicationActive,
                Is.EqualTo(wasApplicationActive)
            );
        }
        finally
        {
            maximized.maximized = false;
            await EditorCaptureSource.WaitForNextEditorUpdateAsync();
            maximized.Close();
        }
    }

    [TestCase("editor")]
    [TestCase("window:CaptureProbe")]
    public async Task Screenshot_MaximizedTargetRemainsMaximized(string screenshotTarget)
    {
        RequireInteractiveEditorWindows();
        var target = OpenScreenshotTestWindow<ConduitCaptureProbeWindow>();
        ExpectStaleFallbackWindowErrorsOnLayoutChange();
        target.maximized = true;
        await EditorCaptureSource.WaitForNextEditorUpdateAsync();

        try
        {
            var result = await InvokeScreenshotWithoutDesktopFocusChangeAsync(
                screenshotTarget
            );
            try
            {
                AssertCapturedImagesHaveVisualVariation(result);
                Assert.That(target.maximized, Is.True);
            }
            finally
            {
                DeleteCapturedImages(result);
            }
        }
        finally
        {
            target.maximized = false;
            await EditorCaptureSource.WaitForNextEditorUpdateAsync();
            target.Close();
        }
    }

    static void ExpectStaleFallbackWindowErrorsOnLayoutChange()
    {
        foreach (var window in Resources.FindObjectsOfTypeAll<EditorWindow>())
        {
            if (window.GetType().FullName != "UnityEditor.FallbackEditorWindow")
                continue;

            // unity's layout pass reports stale placeholders while maximizing an unrelated valid window
            LogAssert.Expect(
                LogType.Error,
                $"Invalid editor window of type: {window.GetType().FullName}, title: {window.titleContent.text}"
            );
        }
    }
}
