#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditorInternal;

namespace Conduit
{
    static partial class ProfilerTool
    {
        const int DefaultCaptureFrameCount = 120;
        const int MaxCaptureFrameCount = 600;
        const double DefaultCaptureDelaySeconds = 1;
        const double MaxCaptureDelaySeconds = 60;

        static async Task<BridgeCommandResult> CaptureAsync(ProfilerOptions options)
        {
            var frames = options.GetInt(
                "frames",
                DefaultCaptureFrameCount,
                1,
                MaxCaptureFrameCount
            );
            var delaySeconds = options.GetDouble(
                "delay_seconds",
                DefaultCaptureDelaySeconds,
                0,
                MaxCaptureDelaySeconds
            );
            var target = options.GetString("target", EditorApplication.isPlaying ? "play_mode" : "edit_mode");
            var fileName = options.GetString("file_name", "");
            if (!TryValidateTarget(target, out var targetDiagnostic))
                return Failure("Unable to capture profile.", targetDiagnostic, null);

            if (delaySeconds > 0)
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds));

            var outputPath = string.IsNullOrWhiteSpace(fileName)
                ? (CapturePath?)null
                : ResolveCapturePath(fileName, allocateDefault: false);
            var boundedCapturePath = outputPath?.AbsolutePath
                ?? Path.Combine(
                    ConduitAssetPathUtility.GetProjectRootPath(),
                    CaptureDirectory,
                    $".capture_{Guid.NewGuid():N}.data"
                );
            var interruptedRecording = ProfilerDriver.enabled;
            var capturedFrames = 0;
            var saved = false;
            try
            {
                try
                {
                    ProfilerUserSettings.ReplaceForCapture(target == "edit_mode", frames);
                    await StopRecordingAsync();
                    ProfilerDriver.ClearAllFrames();
                    ProfilerDriver.enabled = true;

                    var deadlineUtc = DateTime.UtcNow + BuildCaptureTimeout(frames);
                    // Unity records one frame per pass of its main loop, so an idle Editor needs a wake for each
                    while (CountAvailableFrames() < frames && DateTime.UtcNow < deadlineUtc)
                        await EditorWake.NextUpdateAsync();

                    await StopRecordingAsync();
                    capturedFrames = CountAvailableFrames();
                    saved = capturedFrames >= frames && SaveProfile(boundedCapturePath);
                }
                finally
                {
                    // more frames would push the captured ones out of the history.
                    ProfilerUserSettings.Restore(resumeRecording: !saved);
                }

                if (capturedFrames < frames)
                    return Failure("Unable to capture profile.", $"Captured {capturedFrames} of {frames} requested frames before the internal capture deadline.", null);

                if (!saved)
                    return Failure("Unable to capture profile.", "Unity could not write the capture file.", outputPath?.DisplayPath);

                if (!ProfilerDriver.LoadProfile(boundedCapturePath, false))
                {
                    ProfilerDriver.enabled = interruptedRecording;
                    return Failure("Unable to capture profile.", "Unity could not restore the bounded profiler history.", outputPath?.DisplayPath);
                }

                var report = $"Profile captured{(outputPath == null ? "" : " and saved")}!\n"
                             + $"Frame count: {CountAvailableFrames().ToString(CultureInfo.InvariantCulture)}";
                if (outputPath is { } path)
                    report += $"\nFile: {path.DisplayPath}";
                if (interruptedRecording)
                    report += "\nThe Profiler was already recording. The capture replaced those frames, and recording is now off so the captured frames stay available.";
                return BridgeCommandResult.Success(report);
            }
            finally
            {
                if (outputPath is null && File.Exists(boundedCapturePath))
                    File.Delete(boundedCapturePath);
            }
        }

        static bool TryValidateTarget(string target, out string diagnostic)
        {
            if (target != "play_mode" && target != "edit_mode")
            {
                diagnostic = "`target` must be `play_mode` or `edit_mode`.";
                return false;
            }

            if (target == "play_mode" && !EditorApplication.isPlaying)
            {
                diagnostic = "Unity is in Edit Mode. Call `playmode` first, or set `target=edit_mode`.";
                return false;
            }

            if (target == "edit_mode" && EditorApplication.isPlaying)
            {
                diagnostic = "Unity is in Play Mode. Call `editmode` first, or set `target=play_mode`.";
                return false;
            }

            if (EditorApplication.isPaused)
            {
                diagnostic = $"Unity is paused and renders no frames to capture. {EditorModeTransition.ResumeHint}";
                return false;
            }

            diagnostic = string.Empty;
            return true;
        }

        static TimeSpan BuildCaptureTimeout(int frames)
            => TimeSpan.FromSeconds(Math.Min(120, Math.Max(10, frames / 5.0 + 10)));

        /// <summary>Waits until Unity has ended the recording. Only then can its frames be cleared, saved or replaced.</summary>
        /// <remarks>
        /// Unity applies <see cref="ProfilerDriver.enabled"/> once per pass of its main loop, and each pass has at most one update.
        /// If the Profiler is on again before that, no new recording starts and all frames are lost.
        /// </remarks>
        static async Task StopRecordingAsync()
        {
            ProfilerDriver.enabled = false;
            await EditorWake.NextUpdateAsync(); // can still belong to the current pass
            await EditorWake.NextUpdateAsync();
        }
    }
}
