#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Conduit
{
    sealed partial class RecordingSession : IDisposable
    {
        const int SlotCount = 4; // overlaps readback, pipe writing, retained-frame reuse, and the next capture

        readonly object gate = new();
        readonly RecordSettings settings;
        readonly RecordingHooks hooks;
        readonly bool playMode;
        readonly string id;
        readonly EditorCaptureSource source;
        readonly RecordOutputPath outputPath;
        readonly RenderTexture staging;
        readonly CaptureSlot[] slots;
        readonly FfmpegVideoEncoder encoder;
        readonly RecordingAudio audio;
        readonly Thread writerThread;
        readonly TaskCompletionSource<RecordingStatus> completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        readonly TaskCompletionSource<bool> writerCompletion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        readonly Action<RecordingStatus> onCompleted;

        long skippedFrameCount;
        string? endReason;
        string? captureFailure;
        bool paddedDelta;
        double lastUpdate;
        double elapsed;
        bool frameExcluded;
        long scheduledFrameCount;
        long pendingFrameCount;
        long issuedSequenceCount;
        long droppedFrameCount;
        int lastGameFrame;
        int trailingRepeatCount;
        float[]? finalSamples;
        float previousCaptureDeltaTime;
        bool ownsCaptureDeltaTime;
        bool captureEnded;
        bool abortRequested;
        bool completing;
        bool disposed;
        string? abortDiagnostic;
        string? lastCaptureDiagnostic;

        RecordingSession(
            RecordSettings settings,
            RecordingHooks hooks,
            string id,
            EditorCaptureSource source,
            RecordOutputPath outputPath,
            RenderTexture staging,
            CaptureSlot[] slots,
            FfmpegVideoEncoder encoder,
            RecordingAudio audio,
            Action<RecordingStatus> onCompleted)
        {
            this.settings = settings;
            this.hooks = hooks;
            playMode = EditorApplication.isPlaying;
            this.id = id;
            this.source = source;
            this.outputPath = outputPath;
            this.staging = staging;
            this.slots = slots;
            this.encoder = encoder;
            this.audio = audio;
            this.onCompleted = onCompleted;
            writerThread = new(WriteFrames)
            {
                IsBackground = true,
                Name = "Conduit FFmpeg writer",
            };
        }

        internal Task<RecordingStatus> Completion => completion.Task;

        internal RecordingStatus Snapshot()
        {
            var state = captureEnded ? RecordingState.Finalizing
                : playMode && EditorApplication.isPaused ? RecordingState.Paused
                : RecordingState.Recording;
            var gap = EditorApplication.timeSinceStartup - lastUpdate;
            var reason = abortDiagnostic ?? captureFailure ?? endReason;
            if (gap >= 5 && state == RecordingState.Recording)
                reason = $"No capture update for {gap:0} seconds.";
            if (gap >= 5 && state == RecordingState.Finalizing)
                reason = $"{reason} Waiting for the encoder for {gap:0} seconds.";
            return new()
            {
                Id = id,
                State = state,
                Target = settings.Target,
                Path = outputPath.RelativePath,
                PartialPath = settings.AdjustDeltaTime && outputPath.IsMp4 ? outputPath.RelativePartialPath : null,
                Width = staging.width,
                Height = staging.height,
                Encoder = encoder.EncoderName,
                HasAudio = audio.SampleRate > 0,
                Audio = audio.Description,
                FrameRate = settings.FrameRate,
                RecordedFrames = scheduledFrameCount,
                SkippedFrames = skippedFrameCount,
                HeldFrames = droppedFrameCount,
                Reason = reason,
            };
        }

        internal static async Task<RecordingSession> CreateAsync(
            RecordSettings settings,
            string id,
            Action<RecordingStatus> onCompleted)
        {
            ValidateAdjustedTime(settings);
            if (!SystemInfo.supportsAsyncGPUReadback)
                throw new InvalidOperationException(
                    "Recording requires a graphics device with asynchronous GPU readback support."
                );

            var source = await EditorCaptureSource.CreateAsync(settings.Target);
            FfmpegVideoEncoder? encoder = null;
            RecordingAudio? audio = null;
            RenderTexture? staging = null;
            CaptureSlot[]? slots = null;
            try
            {
                ValidateAdjustedTime(settings); // showing a target can span a Play Mode transition
                var hooks = EditorApplication.isPlaying ? RecordingHooks.Project : RecordingHooks.None;
                var width = ScaleEven(source.Width, settings.ResolutionScale);
                var height = ScaleEven(source.Height, settings.ResolutionScale);
                var outputPath = RecordOutputPath.Allocate(
                    ConduitAssetPathUtility.GetProjectRootPath(),
                    settings.Format
                );
                audio = RecordingAudio.Start(settings, hooks, EditorApplication.isPlaying);
                encoder = FfmpegVideoEncoder.Start(settings, outputPath, width, height, audio.SampleRate, audio.Channels);
                staging = GpuCapture.CreateStagingTexture(
                    width,
                    height,
                    readWrite: source.CaptureReadWrite
                );
                slots = CreateSlots(checked(width * height * 4), audio.SlotCapacity);
                var session = new RecordingSession(
                    settings,
                    hooks,
                    id,
                    source,
                    outputPath,
                    staging,
                    slots,
                    encoder,
                    audio,
                    onCompleted
                );
                foreach (var slot in slots)
                    slot.Owner = session;

                return session;
            }
            catch
            {
                if (slots != null)
                    foreach (var slot in slots)
                        slot.Dispose();

                if (staging != null)
                {
                    staging.Release();
                    Object.DestroyImmediate(staging);
                }

                encoder?.Dispose();
                source.Dispose();
                audio?.Dispose();
                throw;
            }
        }

        internal void Start()
        {
            if (settings.AdjustDeltaTime)
            {
                previousCaptureDeltaTime = Time.captureDeltaTime;
                // wait for a newly rendered game frame instead of sampling the partial frame in which capture starts
                Time.captureDeltaTime = 1f / settings.FrameRate + 1e-7f;
                ownsCaptureDeltaTime = true;
                paddedDelta = true;
                lastGameFrame = Time.frameCount;
            }
            else
                lastGameFrame = -1;

            if (playMode)
            {
                EditorApplication.pauseStateChanged += OnPauseStateChanged;
                EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            }

            lastUpdate = EditorApplication.timeSinceStartup;
            EditorApplication.quitting += OnEditorQuitting;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            writerThread.Start();
            try
            {
                if (!settings.AdjustDeltaTime)
                    TickRealtime(lastUpdate);
            }
            catch (Exception exception)
            {
                Abort(exception.Message);
                writerThread.Join();
                throw;
            }

            // capture Unity's synchronization context. stop and writer failures must
            // finish on the main thread even if capture never receives another tick.
            writerCompletion.Task.GetAwaiter().OnCompleted(CompleteOnMainThread);
        }

        void OnPauseStateChanged(PauseState state)
        {
            // Exclude the whole pause even if Unity dispatches no updates until resume.
            lastUpdate = EditorApplication.timeSinceStartup;
            lastGameFrame = Time.frameCount;
        }

        void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingPlayMode)
                Stop("Play Mode ended.");
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            Unsubscribe();
            EndCapture();
            encoder.Dispose();
            source.Dispose();
            staging.Release();
            Object.DestroyImmediate(staging);
            foreach (var slot in slots)
                slot.Dispose();
        }

        internal void Tick()
        {
            if (writerCompletion.Task.IsCompleted)
                return;

            AbortStalledEncoder();
            if (captureEnded)
                return;

            try
            {
                // a paused recording writes nothing, so it would not notice otherwise
                if (encoder.HasExited)
                    throw encoder.FindCause(new IOException("FFmpeg ended before the recording did."));
                if (settings.AdjustDeltaTime)
                    TickAdjustedTime();
                else
                    TickRealtime(EditorApplication.timeSinceStartup);
            }
            catch (Exception exception)
            {
                FailCapture(exception.Message);
            }
        }

        void TickAdjustedTime()
        {
            if (!EditorApplication.isPlaying)
            {
                Stop("Play Mode ended.");
                return;
            }

            var gameFrame = Time.frameCount;
            if (EditorApplication.isPaused)
            {
                lastGameFrame = gameFrame;
                return;
            }
            if (gameFrame == lastGameFrame)
                return;

            if (gameFrame != lastGameFrame + 1)
            {
                FailCapture("Unity advanced more than one game frame between adjusted-time captures.");
                return;
            }

            lastGameFrame = gameFrame;
            lastUpdate = EditorApplication.timeSinceStartup;
            // both the initial timing adjustment and continuity track rendered frames, not output frames
            if (paddedDelta)
            {
                Time.captureDeltaTime = 1f / settings.FrameRate;
                paddedDelta = false;
            }

            if (hooks.ShouldCaptureFrame?.Invoke() == false)
            {
                skippedFrameCount++;
                return;
            }

            if (captureEnded) // the project hook can end the session
                return;

            var slot = AcquireSlot(block: true);
            if (slot == null) // the writer failed or was aborted, which ends the session
                return;

            try
            {
                if (!source.TryCapture(staging, out var diagnostic))
                {
                    if (!ScreenshotTool.ShowsOtherTab)
                        throw new InvalidOperationException(diagnostic);
                    if (scheduledFrameCount == 0)
                        return;
                    // staging still holds the previous image
                    droppedFrameCount++;
                }

                // Attach this completed game frame's samples before making it visible to the writer.
                slot.SampleCount = audio.Capture(scheduledFrameCount, slot.Samples);
                if (captureEnded) // a project audio callback may stop the session
                    return;
                IssueReadback(slot, repeatPrevious: 0);
            }
            finally
            {
                if (slot.State == SlotState.Reserved)
                    ReleaseUnusedSlot(slot);
            }

            scheduledFrameCount++;
            if (scheduledFrameCount == settings.FrameCount)
                Stop(settings.EndReason);
        }

        void TickRealtime(double now)
        {
            if (playMode && EditorApplication.isPaused)
                return;

            var delta = Math.Max(0d, now - lastUpdate);
            lastUpdate = now;
            if (hooks.ShouldCaptureFrame != null && lastGameFrame != Time.frameCount)
            {
                lastGameFrame = Time.frameCount;
                frameExcluded = !hooks.ShouldCaptureFrame();
                if (frameExcluded)
                    skippedFrameCount++;
            }
            if (frameExcluded || captureEnded)
                return;

            elapsed += delta;
            var dueFrameCount = Math.Min(
                settings.FrameCount!.Value,
                checked((long)Math.Floor(elapsed * settings.FrameRate) + 1L)
            );
            while (scheduledFrameCount < dueFrameCount)
            {
                audio.ScheduleRealtime(scheduledFrameCount);
                if (captureEnded)
                    return;
                pendingFrameCount++;
                scheduledFrameCount++;
            }

            if (pendingFrameCount > 0)
            {
                if (!source.IsValid)
                {
                    FailCapture($"The recording target '{settings.Target}' was closed during capture.");
                    return;
                }

                var slot = AcquireSlot(block: false);
                if (slot != null)
                {
                    if (source.TryCapture(staging, out var diagnostic))
                    {
                        // real-time capture samples only the newest image; ffmpeg repeats the
                        // previous image for missed deadlines without ever stalling the editor.
                        var repeatPrevious = checked((int)Math.Min(int.MaxValue, pendingFrameCount - 1));
                        IssueReadback(slot, repeatPrevious);
                        droppedFrameCount += repeatPrevious;
                        pendingFrameCount = 0;
                    }
                    else
                    {
                        lastCaptureDiagnostic = diagnostic;
                        ReleaseUnusedSlot(slot);
                    }
                }
            }

            if (scheduledFrameCount == settings.FrameCount)
                Stop(settings.EndReason);
        }

    }
}
