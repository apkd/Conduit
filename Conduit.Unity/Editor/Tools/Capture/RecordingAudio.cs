#nullable enable

using System;
using System.Threading;
using Unity.Collections;

namespace Conduit
{
    // One output clock drives the image and the source. Never ask a game for the
    // "latest" samples on the writer thread: readback can finish several frames late.
    sealed class RecordingAudio : IDisposable
    {
        const int ProjectSampleRate = 48000;
        const int ProjectChannels = 2;

        readonly RecordingHooks? project;
        readonly UnityRecordingAudio? unity;
        readonly int frameRate;
        readonly float[]? realtime;
        readonly int blockSize;
        long written;
        bool disposed;

        internal readonly string Description;
        internal readonly int SampleRate;
        internal readonly int Channels;
        internal readonly int SlotCapacity;

        RecordingAudio(string reason) => Description = $"Silent: {reason}";

        RecordingAudio(RecordSettings settings, RecordingHooks? project, UnityRecordingAudio? unity)
        {
            this.project = project;
            this.unity = unity;
            frameRate = settings.FrameRate;
            SampleRate = unity?.SampleRate ?? ProjectSampleRate;
            Channels = unity?.Channels ?? ProjectChannels;
            var codec = settings.Format == "webm" ? "Opus" : "AAC";
            Description = $"{(unity == null ? "Project" : "Unity")} · {SampleRate} Hz {(Channels == 1 ? "mono" : "stereo")} → {codec}";

            // Unity returns whole DSP blocks, e.g. 0 or 1024 sample frames at 60 fps.
            blockSize = ((SampleRate + frameRate - 1) / frameRate + (unity?.BlockFrames ?? 0)) * Channels;
            if (settings.AdjustDeltaTime)
                SlotCapacity = blockSize;
            else
                realtime = new float[10 * frameRate * blockSize]; // ten seconds, independent of resolution
        }

        internal static RecordingAudio Start(RecordSettings settings, RecordingHooks hooks, bool playMode)
        {
            if (!settings.Audio)
                return new("disabled by caller.");
            if (settings.Format == "gif")
                return new("GIF has no audio track.");
            if (!playMode)
                return new("Edit Mode.");

            if (hooks.ReadAudio != null)
            {
                var audio = new RecordingAudio(settings, hooks, null);
                try
                {
                    hooks.BeginAudio?.Invoke(settings.FrameRate, settings.AdjustDeltaTime);
                    return audio;
                }
                catch
                {
                    audio.Dispose();
                    throw;
                }
            }

            // Unity requires one render per game frame; missing calls discard audio instead of freezing it.
            if (!settings.AdjustDeltaTime || hooks.ShouldCaptureFrame != null)
                return new("real-time or filtered recording requires a project audio provider.");

            var renderer = UnityRecordingAudio.TryStart(out var reason);
            return renderer == null ? new(reason) : new(settings, null, renderer);
        }

        internal float[]? Drain(long frames) => unity?.Drain(frames, frameRate);

        internal int Capture(long frame, NativeArray<float> buffer)
        {
            if (unity != null)
                return unity.Render(buffer);
            if (project == null)
                return 0;
            var samples = buffer.AsSpan()[..FloatCount(frame, frameRate)];
            Mix(samples);
            return samples.Length;
        }

        internal static int FloatCount(long frame, int frameRate)
        {
            // Difference of cumulative totals within one second. No drift or long-session overflow.
            var index = (int)(frame % frameRate);
            return ((index + 1) * ProjectSampleRate / frameRate - index * ProjectSampleRate / frameRate)
                   * ProjectChannels;
        }

        void Mix(Span<float> samples)
        {
            samples.Clear(); // a silent interval must not replay samples from a previous use of the slot
            project!.ReadAudio!(samples);
        }

        // Real-time video may reuse a previous picture, but each interval needs its own samples.
        // Publishing the corresponding capture slot also publishes all its preceding audio blocks.
        internal void ScheduleRealtime(long frame)
        {
            if (realtime == null)
                return;
            if (frame - Volatile.Read(ref written) >= realtime.Length / blockSize)
                throw new InvalidOperationException("FFmpeg fell more than ten seconds behind real-time audio.");
            Mix(RealtimeBlock(frame));
        }

        Span<float> RealtimeBlock(long frame) =>
            realtime.AsSpan((int)(frame % (realtime!.Length / blockSize)) * blockSize, FloatCount(frame, frameRate));

        internal ReadOnlySpan<float> RealtimeFrame(long frame)
            => realtime == null ? default : RealtimeBlock(frame);

        internal void FramesWritten(long count)
        {
            if (realtime != null)
                Volatile.Write(ref written, count);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            unity?.Dispose();
            project?.EndAudio?.Invoke();
        }
    }
}
