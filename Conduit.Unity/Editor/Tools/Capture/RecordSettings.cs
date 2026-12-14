#nullable enable

using System;
using System.Globalization;

namespace Conduit
{
    readonly struct RecordSettings
    {
        internal RecordSettings(
            string target,
            double? durationSeconds,
            bool adjustDeltaTime,
            int frameRate,
            float resolutionScale,
            string format,
            int crf,
            bool audio = true)
        {
            target = target.Trim();
            if (target.Length == 0)
                throw new InvalidOperationException("Recording target was empty.");

            format = format.Trim().ToLowerInvariant();
            var longPlay = adjustDeltaTime && format is not ("webm" or "gif");
            if (durationSeconds is { } duration)
            {
                if (!double.IsFinite(duration) || duration <= 0 || !longPlay && duration > 1800)
                    throw new InvalidOperationException(longPlay
                        ? "durationSeconds must be positive and finite."
                        : "durationSeconds must be greater than zero and at most 1800.");
            }
            else if (!longPlay)
                throw new InvalidOperationException("Omitting durationSeconds requires fixed-step MP4 recording.");

            if (frameRate is < 1 or > 240)
                throw new InvalidOperationException("frameRate must be from 1 through 240.");

            if (!float.IsFinite(resolutionScale) || resolutionScale is < 0.1f or > 1f)
                throw new InvalidOperationException("resolution_scale must be from 0.1 through 1.0.");

            if (format is not ("auto" or "x264" or "x265" or "x264_hw" or "x265_hw" or "webm" or "gif"))
                throw new InvalidOperationException(
                    "format must be auto, x264, x265, x264_hw, x265_hw, webm, or gif."
                );

            var maximumCrf = format == "webm" ? 63 : 51;
            if (format != "gif" && (crf is < 0 || crf > maximumCrf))
                throw new InvalidOperationException($"crf must be from 0 through {maximumCrf} for {format}.");

            Target = target;
            AdjustDeltaTime = adjustDeltaTime;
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
        internal long? FrameCount { get; }
        internal bool Audio { get; }

        internal static RecordSettings Parse(string[] args)
        {
            var duration = Get("duration_seconds", "");
            return new(
                Get("target"),
                duration.Length == 0 ? null : ParseDouble(duration),
                ParseBool("adjust_delta_time"),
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

                return fallback ?? throw new InvalidOperationException($"Missing record argument '{key}'.");
            }

            int ParseInt(string key)
                => int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : throw new InvalidOperationException($"Record argument '{key}' was not an integer.");

            float ParseFloat(string key)
                => float.TryParse(Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : throw new InvalidOperationException($"Record argument '{key}' was not a number.");

            static double ParseDouble(string text)
                => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : throw new InvalidOperationException("durationSeconds was not a number.");

            bool ParseBool(string key, string? fallback = null)
                => bool.TryParse(Get(key, fallback), out var value)
                    ? value
                    : throw new InvalidOperationException($"Record argument '{key}' was not true or false.");
        }
    }
}
