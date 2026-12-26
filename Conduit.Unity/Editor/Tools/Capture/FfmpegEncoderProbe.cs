#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class FfmpegEncoderProbe
    {
        static readonly object cacheGate = new();
        static readonly Dictionary<string, ProbeResult> probeCache = new(StringComparer.Ordinal);

        internal static void RequireAudio(string codec)
        {
            var probe = Probe(codec, () => new[]
            {
                "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
                "-frames:a", "1", "-c:a", codec,
            });
            if (!probe.Supported)
                throw new InvalidOperationException($"FFmpeg audio encoder `{codec}` is unavailable: {probe.Diagnostic}");
        }

        internal static ProbeResult Probe(FfmpegEncoderSpec spec, int width, int height) =>
            Probe($"{spec.ProbeKey} {width}x{height}", () =>
            {
                var arguments = new List<string>(spec.PreInputArguments)
                {
                    "-f", "lavfi",
                    "-i", $"color=c=black:s={width}x{height}:r=1:d=1",
                    "-frames:v", "1",
                    "-an",
                    "-vf", spec.ProbeFilter,
                };
                arguments.AddRange(spec.CodecArguments);
                return arguments;
            });

        static ProbeResult Probe(string key, Func<IReadOnlyList<string>> arguments)
        {
            lock (cacheGate)
                if (probeCache.TryGetValue(key, out var cached))
                    return cached;

            var result = ProbeCore(arguments());
            if (result.Cacheable)
                lock (cacheGate)
                    probeCache[key] = result;

            return result;
        }

        static ProbeResult ProbeCore(IReadOnlyList<string> arguments)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = FfmpegExecutable.Path,
                    UseShellExecute = false,
                    RedirectStandardOutput = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                foreach (var argument in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-y" })
                    startInfo.ArgumentList.Add(argument);
                foreach (var argument in arguments)
                    startInfo.ArgumentList.Add(argument);
                foreach (var argument in new[] { "-f", "null", "-" })
                    startInfo.ArgumentList.Add(argument);

                using var process = Process.Start(startInfo)
                                    ?? throw new InvalidOperationException("FFmpeg did not start.");
                var stderrTask = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(15_000))
                {
                    try { process.Kill(); }
                    catch { }

                    return new(false, "probe timed out", cacheable: false);
                }

                var stderr = stderrTask.GetAwaiter().GetResult().Trim();
                return process.ExitCode == 0
                    ? new(true, string.Empty, cacheable: true)
                    : new(false, CondenseDiagnostic(stderr, "encoder probe failed"), cacheable: true);
            }
            catch (Exception exception)
            {
                return new(false, exception.Message, cacheable: false);
            }
        }

        /// <summary>Returns the end of FFmpeg's error output, where it names the actual problem.</summary>
        internal static string CondenseDiagnostic(string value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
                return fallback;

            const int maximumLength = 800;
            var trimmed = value.Trim();
            return trimmed.Length <= maximumLength
                ? trimmed
                : trimmed[(trimmed.Length - maximumLength)..];
        }

        internal readonly struct ProbeResult
        {
            internal ProbeResult(bool supported, string diagnostic, bool cacheable)
            {
                Supported = supported;
                Diagnostic = diagnostic;
                Cacheable = cacheable;
            }

            internal bool Supported { get; }
            internal string Diagnostic { get; }
            internal bool Cacheable { get; }
        }
    }
}
