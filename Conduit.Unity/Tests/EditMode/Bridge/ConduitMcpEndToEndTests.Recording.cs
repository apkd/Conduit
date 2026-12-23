#nullable enable

#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Conduit;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

public sealed partial class ConduitMcpEndToEndTests
{
    [Test]
    [Order(24)]
    public async Task Record_OpenEndedCaptureAllowsControlDuringConcurrentWaits()
    {
        // Only fixed-step movies can omit the duration.
        var previousId = ConduitRecorder.Status.Id;
        var invalid = await StartAsync(adjustDeltaTime: false);
        Assert.That(invalid.IsError, Is.True, invalid.Text);
        Assert.That(ConduitRecorder.Status.Id, Is.EqualTo(previousId));
        AssertSuccessful(await RecordAsync("status"));

        if (!ConduitTestEnvironment.SupportsRenderedScreenshots || !SystemInfo.supportsAsyncGPUReadback)
            return;

        try { FfmpegEncoderSelector.Select("x264", 23); }
        catch (InvalidOperationException) { return; }

        var originalOptionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
        var originalOptions = EditorSettings.enterPlayModeOptions;
        string? recordingId = null;
        EditorWindow? game = null;
        var selectedTab = ConduitEditorWindowDocking.DockAreaType?.GetProperty("selected");
        object? previousIndex = null;
        bool wasMaximized = false;
        try
        {
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload;
            AssertSuccessful(await client.CallToolAsync(BridgeCommandTypes.PlayMode, Args(("projectPath", projectPath))));

            game = Resources.FindObjectsOfTypeAll<EditorWindow>().FirstOrDefault(w => w.GetType().Name == "GameView");
            if (game != null)
            {
                wasMaximized = game.maximized;
                // maximizing destroys sibling windows; only their index survives the layout restore
                if (ConduitEditorWindowDocking.GetDockArea(game) is { } dock)
                    previousIndex = selectedTab?.GetValue(dock);
                game.maximized = true;
                await EditorCaptureSource.WaitForNextEditorUpdateAsync();
            }

            var originalDelta = Time.captureDeltaTime;
            AssertSuccessful(await StartAsync(adjustDeltaTime: true));
            recordingId = ConduitRecorder.Status.Id;
            await WaitForAsync(status => status.RecordedFrames > 0);

            using var cancel = new CancellationTokenSource();
            var waiting = RecordAsync("wait");
            var cancelled = RecordAsync("wait", cancel.Token);
            AssertSuccessful(await RecordAsync("status"));
            Assert.That(cancelled.IsCompleted, Is.False);
            cancel.Cancel();
            try
            {
                Assert.Fail("Cancelled wait returned normally: " + (await cancelled).Text);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }

            await ExecuteSnippetAsync("EditorApplication.isPaused = true;", default);
            await WaitForAsync(status => status.State == RecordingState.Paused);
            var pausedFrames = ConduitRecorder.Status.RecordedFrames;
            // force the same host change on versions that don't automatically restore the dock on pause
            if (game != null && game.maximized)
                game.maximized = false;
            AssertSuccessful(await RecordAsync("status"));
            Assert.That(ConduitRecorder.Status.RecordedFrames, Is.EqualTo(pausedFrames));

            // Resume only after the C# waiter has subscribed.
            var snippet = ExecuteSnippetAsync(@"
                var completion = Conduit.ConduitRecorder.WaitAsync(ct);
                EditorApplication.isPaused = false;
                return (await completion).Path;", default);
            await WaitForAsync(status => status.RecordedFrames > pausedFrames);
            Assert.That(waiting.IsCompleted, Is.False);
            Assert.That(snippet.IsCompleted, Is.False);
            Assert.That(ConduitRecorder.Status.HeldFrames, Is.Zero);

            // both views usually share a dock, so the screenshot hides the recorded one.
            // the screenshot tool would wait for the snippet above.
            if (game != null)
                game.maximized = false;
            AssertCapturedImageExists(await ScreenshotTool.CaptureAsync("scene_view"));
            var framesBeforeScreenshotEnded = ConduitRecorder.Status.RecordedFrames;
            await WaitForAsync(status => status.RecordedFrames > framesBeforeScreenshotEnded);

            var stopped = await RecordAsync("stop");
            AssertSuccessful(stopped);
            var done = ConduitRecorder.Status;
            Assert.That(done.Id, Is.EqualTo(recordingId));
            Assert.That(done.State, Is.EqualTo(RecordingState.Completed), done.Reason);
            Assert.That(Time.captureDeltaTime, Is.EqualTo(originalDelta));
            Assert.That(done.Path, Is.Not.Null.And.Not.Empty);
            Assert.That(new FileInfo(ToAbsoluteProjectPath(done.Path!)).Length, Is.Positive);
            AssertSuccessful(await waiting, done.Path!);
            Assert.That(await snippet, Does.Contain(done.Path!));
        }
        finally
        {
            try
            {
                EditorApplication.isPaused = false;
                if (recordingId != null && ConduitRecorder.Status.Id == recordingId)
                {
                    var result = await ConduitRecorder.StopAsync();
                    if (result.Path is { Length: > 0 } path)
                        File.Delete(ToAbsoluteProjectPath(path));
                    if (result.PartialPath is { Length: > 0 } partial)
                        File.Delete(ToAbsoluteProjectPath(partial));
                }
            }
            finally
            {
                if (game != null)
                {
                    game.maximized = wasMaximized;
                    if (previousIndex != null && ConduitEditorWindowDocking.GetDockArea(game) is { } dock)
                        selectedTab!.SetValue(dock, previousIndex);
                }
                try { await RestoreEditModeAsync(); }
                finally
                {
                    EditorSettings.enterPlayModeOptions = originalOptions;
                    EditorSettings.enterPlayModeOptionsEnabled = originalOptionsEnabled;
                }
            }
        }

        Task<McpToolCallResult> StartAsync(bool adjustDeltaTime) => client.CallToolAsync(
            BridgeCommandTypes.Record, Args(("projectPath", projectPath), ("action", "start"),
                ("adjustDeltaTime", adjustDeltaTime), ("audio", false), ("format", "x264"), ("resolutionScale", 0.25f)));

        Task<McpToolCallResult> RecordAsync(string action, CancellationToken ct = default) => client.CallToolAsync(
            BridgeCommandTypes.Record, Args(("projectPath", projectPath), ("action", action)),
            action == "wait" ? null : TimeSpan.FromSeconds(30), ct);

        static async Task WaitForAsync(Func<RecordingStatus, bool> condition)
        {
            var deadline = EditorApplication.timeSinceStartup + 15;
            while (!condition(ConduitRecorder.Status))
            {
                if (ConduitRecorder.Status.State == RecordingState.Failed || EditorApplication.timeSinceStartup >= deadline)
                    Assert.Fail($"Recording did not advance: {ConduitRecorder.Status}");
                await Task.Yield();
            }
        }
    }
}
#endif
