#nullable enable

using System;
using System.Globalization;
using UnityEditor;

namespace Conduit
{
    sealed class RecordSettings
    {
        internal RecordSettings(
            string target,
            double? durationSeconds,
            bool? adjustDeltaTime,
            int frameRate,
            float resolutionScale,
            string format,
            int crf,
            bool audio = true)
        {
            target = target.Trim();
            if (target.Length == 0)
                throw new ToolInputException("Recording target was empty.");

            format = format.Trim().ToLowerInvariant();
            AdjustDeltaTime = adjustDeltaTime ?? EditorApplication.isPlaying;
            var longPlay = AdjustDeltaTime && format is not ("webm" or "gif");
            if (durationSeconds is { } duration)
            {
                if (!double.IsFinite(duration) || duration <= 0 || !longPlay && duration > 1800)
                    throw new ToolInputException(longPlay
                        ? "`durationSeconds` must be positive and finite."
                        : "`durationSeconds` must be greater than zero and at most 1800.");
            }
            else if (!longPlay)
                throw new ToolInputException("Set `durationSeconds`. Only fixed-step MP4 recording in Play Mode works without it.");

            if (frameRate is < 1 or > 240)
                throw new ToolInputException("`frameRate` must be from 1 through 240.");

            if (!float.IsFinite(resolutionScale) || resolutionScale is < 0.1f or > 1f)
                throw new ToolInputException("`resolutionScale` must be from 0.1 through 1.0.");

            if (format is not ("auto" or "x264" or "x265" or "x264_hw" or "x265_hw" or "webm" or "gif"))
                throw new ToolInputException(
                    "`format` must be `auto`, `x264`, `x265`, `x264_hw`, `x265_hw`, `webm` or `gif`."
                );

            var maximumCrf = format == "webm" ? 63 : 51;
            if (format != "gif" && (crf is < 0 || crf > maximumCrf))
                throw new ToolInputException($"`crf` must be from 0 through {maximumCrf} for `{format}`.");

            Target = target;
            FrameRate = frameRate;
            ResolutionScale = resolutionScale;
            Format = format;
            Crf = crf;
            Audio = audio;
            FrameCount = durationSeconds.HasValue
                ? checked((long)Math.Ceiling(durationSeconds.Value * frameRate))
                : null;
        }

        internal string Target { get; }
        internal bool AdjustDeltaTime { get; }
        internal int FrameRate { get; }
        internal float ResolutionScale { get; }
        internal string Format { get; }
        internal int Crf { get; }
        internal long? FrameCount { get; private set; }
        internal bool Audio { get; }
        internal string EndReason { get; private set; } = "Output duration reached.";

        /// <summary>Ends an open-ended recording that an agent may forget to stop.</summary>
        /// <returns>What the agent should know about the limit, or null for a recording with its own duration.</returns>
        internal string? LimitOpenEnded()
        {
            const int minutes = 30;
            if (FrameCount != null)
                return null;

            FrameCount = minutes * 60L * FrameRate;
            EndReason = $"Stopped after {minutes} minutes of output, the limit without `durationSeconds`.";
            return $"Stops after {minutes} minutes of output. Set `durationSeconds` to record longer.";
        }

        internal static RecordSettings Parse(string[] args)
        {
            var duration = Get("duration_seconds", "");
            return new(
                Get("target"),
                duration.Length == 0 ? null : ParseDouble(duration),
                Get("adjust_delta_time", "").Length == 0 ? null : ParseBool("adjust_delta_time"),
                ParseInt("frame_rate"),
                ParseFloat("resolution_scale"),
                Get("format"),
                ParseInt("crf"),
                ParseBool("audio", "true")
            );

            string Get(string key, string? fallback = null)
            {
                var prefix = key + "=";
                foreach (var argument in args)
                    if (argument.StartsWith(prefix, StringComparison.Ordinal))
                        return argument[prefix.Length..];

                return fallback ?? throw new ToolInputException($"Missing record argument `{key}`.");
            }

            int ParseInt(string key)
                => int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : throw new ToolInputException($"Record argument `{key}` was not an integer.");

            float ParseFloat(string key)
                => float.TryParse(Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : throw new ToolInputException($"Record argument `{key}` was not a number.");

            static double ParseDouble(string text)
                => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : throw new ToolInputException("`durationSeconds` was not a number.");

            bool ParseBool(string key, string? fallback = null)
                => bool.TryParse(Get(key, fallback), out var value)
                    ? value
                    : throw new ToolInputException($"Record argument `{key}` was not true or false.");
        }
    }
}
