#nullable enable

using System;

namespace Conduit
{
    static class FfmpegEncoderSelector
    {
        /// <summary>Picks the first encoder that works at the given size. Hardware encoders reject small images.</summary>
        internal static FfmpegEncoderSpec Select(string format, int crf, int width = 256, int height = 256)
        {
            var candidates = FfmpegEncoderCatalog.BuildCandidates(format, crf);
            using var pooledDiagnostic = ConduitPool.GetStringBuilder(out var diagnostic);
            foreach (var candidate in candidates)
            {
                var probe = FfmpegEncoderProbe.Probe(candidate, width, height);
                if (probe.Supported)
                    return candidate;

                diagnostic.Append(candidate.DisplayName)
                    .Append(": ")
                    .AppendLine(probe.Diagnostic);
            }

            var detail = diagnostic.ToTrimmedString();
            throw new InvalidOperationException(
                $"No working FFmpeg encoder was found for format `{format}` at {width}x{height}. {detail}"
            );
        }
    }
}
