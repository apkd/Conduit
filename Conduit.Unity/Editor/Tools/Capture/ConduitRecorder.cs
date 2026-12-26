#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
    /// <summary>Controls the single Editor recording shared with MCP. Call on the Unity main thread.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public static class ConduitRecorder
    {
        const string LastResultKey = "Conduit.Record.LastResult";
        static RecordingSession? active;
        static RecordingStatus? starting;
        static RecordingStatus? last;

        /// <summary>The current recording, or the latest terminal result until another recording starts.</summary>
        public static RecordingStatus Status => active?.Snapshot() ?? starting ?? LastResult;

        internal static bool IsRecording => active != null || starting != null;

        // the connection pumps every Editor update, even without an attached client
        internal static void Tick() => active?.Tick();

        static RecordingStatus LastResult => last ??=
            JsonUtility.FromJson<RecordingStatus>(SessionState.GetString(LastResultKey, string.Empty)) ?? new();

        /// <summary>
        /// Starts capture without waiting for completion. Omit duration for open-ended fixed-step MP4.
        /// Without <paramref name="adjustDeltaTime"/>, Play Mode records in fixed steps and Edit Mode in real time.
        /// In Play Mode the project's Conduit.RecordingProvider can select frames and supply the mix.
        /// Otherwise unfiltered fixed-step movies use Unity audio when available. Set audio to false for silence.
        /// </summary>
        /// <remarks>
        /// Define a static class named <c>Conduit.RecordingProvider</c> in one game assembly.
        /// Its optional static methods run on the main thread: <c>bool ShouldCaptureFrame()</c>
        /// selects frames, and <c>void ReadAudio(Span&lt;float&gt; samples)</c> fills a zeroed
        /// buffer of interleaved stereo floats at 48 kHz. Advance the mix only when asked.
        /// Real-time catch-up can request several consecutive intervals for a single image.
        /// For setup and cleanup, provide both <c>void BeginAudio(int frameRate, bool fixedStep)</c>
        /// and <c>void EndAudio()</c>. Cleanup can follow a failed start.
        /// </remarks>
        public static Task<RecordingStatus> StartAsync(
            string target = "game_view",
            double? durationSeconds = null,
            bool? adjustDeltaTime = null,
            int frameRate = 60,
            float resolutionScale = 1f,
            string format = "auto",
            int crf = 23,
            bool audio = true)
            => StartAsync(new RecordSettings(
                target, durationSeconds, adjustDeltaTime, frameRate, resolutionScale, format, crf, audio));

        internal static async Task<RecordingStatus> StartAsync(RecordSettings settings)
        {
            if (IsRecording)
                throw new ToolInputException("A recording is already in progress.");

            // reserve the session before showing the capture target, which can take several Editor updates
            starting = new()
            {
                Id = Guid.NewGuid().ToString("N"),
                State = RecordingState.Starting,
                Target = settings.Target,
                FrameRate = settings.FrameRate,
            };
            try
            {
                active = await RecordingSession.CreateAsync(settings, starting.Id, OnCompleted);
                active.Start();
                return active.Snapshot();
            }
            catch
            {
                active?.Dispose();
                active = null;
                throw;
            }
            finally
            {
                starting = null;
            }
        }

        /// <summary>Stops accepting frames and waits for pending readbacks and encoding, even while paused.</summary>
        public static Task<RecordingStatus> StopAsync()
        {
            active?.Stop();
            return WaitAsync();
        }

        internal static RecordingStatus RequestStop()
        {
            if (starting != null)
                throw new ToolInputException("Recording is still starting. Wait for StartAsync to return.");

            active?.Stop();
            return Observe(null);
        }

        /// <summary>Waits for the current recording. Cancellation affects only this caller.</summary>
        public static async Task<RecordingStatus> WaitAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (starting != null)
                throw new ToolInputException("Recording is still starting. Wait for StartAsync to return.");

            if (active == null)
                return LastResult.State != RecordingState.Idle
                    ? LastResult
                    : throw new ToolInputException("No recording has started.");

            var completion = active.Completion;
            if (ct.CanBeCanceled)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = ct.Register(() => cancelled.TrySetResult(true));
                if (await Task.WhenAny(completion, cancelled.Task) != completion)
                    ct.ThrowIfCancellationRequested();
            }

            return await completion;
        }

        internal static RecordingStatus Observe(string? id)
        {
            var current = Status;
            if (current.State == RecordingState.Idle)
                throw new ToolInputException("No recording has started.");
            if (string.IsNullOrEmpty(id) || current.Id == id)
                return current;
            if (LastResult.Id == id)
                return LastResult;

            throw new ToolInputException("The requested recording is no longer available.");
        }

        static void OnCompleted(RecordingStatus result)
        {
            active = null;
            last = result;
            SessionState.SetString(LastResultKey, JsonUtility.ToJson(result));
            if (result.State == RecordingState.Failed)
                ConduitDiagnostics.Warn($"Recording failed: {result.Reason}");
        }
    }
}
