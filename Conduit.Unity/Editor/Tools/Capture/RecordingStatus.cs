#nullable enable

using System;
using UnityEngine;

namespace Conduit
{
    /// <summary>Lifecycle of the Editor's recording, including time spent draining the encoder.</summary>
    public enum RecordingState
    {
        Idle, Starting, Recording, Paused, Finalizing, Completed, Failed
    }

    /// <summary>A snapshot of one recording. Paths are relative to the Unity project.</summary>
    [Serializable]
    public sealed class RecordingStatus
    {
        internal RecordingStatus() { }

        /// <summary>Identifies the same recording across calls and a script reload.</summary>
        [field: SerializeField] public string? Id { get; internal set; }
        [field: SerializeField] public RecordingState State { get; internal set; }
        /// <summary>Intended output while running, or the published file after completion.</summary>
        [field: SerializeField] public string? Path { get; internal set; }
        /// <summary>Recoverable MP4 in progress, or remaining after an encoder failure.</summary>
        [field: SerializeField] public string? PartialPath { get; internal set; }
        [field: SerializeField] public string? Target { get; internal set; }
        [field: SerializeField] public string? Encoder { get; internal set; }
        /// <summary>Whether the session selected an audio track.</summary>
        [field: SerializeField] public bool HasAudio { get; internal set; }
        /// <summary>The selected mix and codec, or the reason this recording is silent.</summary>
        [field: SerializeField] public string? Audio { get; internal set; }
        [field: SerializeField] public int Width { get; internal set; }
        [field: SerializeField] public int Height { get; internal set; }
        [field: SerializeField] public int FrameRate { get; internal set; }
        /// <summary>Output frames scheduled, including held frames in real-time mode.</summary>
        [field: SerializeField] public long RecordedFrames { get; internal set; }
        /// <summary>Game frames excluded by the predicate, consuming no output time.</summary>
        [field: SerializeField] public long SkippedFrames { get; internal set; }
        /// <summary>Output frames that repeat an image: missed real-time deadlines, or a screenshot hid the view.</summary>
        [field: SerializeField] public long HeldFrames { get; internal set; }
        [field: SerializeField] public string? Reason { get; internal set; }
        public double OutputSeconds => FrameRate == 0 ? 0 : (double)RecordedFrames / FrameRate;

        internal bool IsActive => State is RecordingState.Starting or RecordingState.Recording
            or RecordingState.Paused or RecordingState.Finalizing;

        public override string ToString()
        {
            if (State == RecordingState.Idle)
                return "No recording.";

            var description = $"{State}: {Path ?? PartialPath ?? Target}\n";
            if (Encoder != null)
                description += $"{Target}; {Width}x{Height} at {FrameRate} fps; encoder: {Encoder}.\n";

            if (Audio != null)
                description += $"Audio: {Audio}\n";

            description += FormattableString.Invariant(
                $"Output: {OutputSeconds:0.###}s; recorded: {RecordedFrames}; skipped: {SkippedFrames}; held: {HeldFrames}.");
            if (!string.IsNullOrEmpty(PartialPath) && !string.IsNullOrEmpty(Path))
                description += $"\nIn progress: {PartialPath}";
            if (!string.IsNullOrEmpty(Reason))
                description += $"\n{Reason}";
            return description;
        }
    }
}
