#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Unity.Collections;

namespace Conduit
{
    /// <summary>Streams native RGBA frames into an isolated FFmpeg encoder process.</summary>
    sealed class FfmpegVideoEncoder : IDisposable
    {
        const int ProcessTimeoutMilliseconds = 30 * 60 * 1000;
        const int MaximumDiagnosticCharacters = 32 * 1024;
        internal const int StallSeconds = 20;

        readonly object diagnosticGate = new();
        readonly object processGate = new();
        readonly StringBuilder diagnostic = new();
        readonly FfmpegEncoderSpec spec;
        readonly RecordOutputPath outputPath;
        readonly bool fragmented;
        readonly FfmpegAviPipe? avi;
        Process? process;
        long writeStarted;
        bool wroteFrame;
        bool aborted;
        bool finished;

        FfmpegVideoEncoder(
            FfmpegEncoderSpec spec,
            RecordOutputPath outputPath,
            int width,
            int height,
            RecordSettings settings,
            int sampleRate,
            int channels)
        {
            this.spec = spec;
            this.outputPath = outputPath;
            fragmented = settings.AdjustDeltaTime && outputPath.IsMp4;
            var audioCodec = sampleRate > 0 ? outputPath.IsMp4 ? "aac" : "libopus" : null;
            if (audioCodec != null)
                FfmpegEncoderProbe.RequireAudio(audioCodec);

            process = StartPrimaryProcess(width, height, settings.FrameRate, audioCodec);
            if (audioCodec == null)
                return;

            try
            {
                avi = new(process.StandardInput.BaseStream, width, height, settings.FrameRate, sampleRate, channels);
            }
            catch
            {
                Abort();
                process.Dispose();
                throw;
            }
        }

        internal string EncoderName => spec.DisplayName;

        /// <summary>Whether FFmpeg has not accepted a frame for so long that it probably hangs.</summary>
        internal bool IsStalled
            => Volatile.Read(ref writeStarted) is var started && started != 0
               && Stopwatch.GetTimestamp() - started > StallSeconds * Stopwatch.Frequency;

        internal bool HasExited
        {
            get
            {
                lock (processGate)
                    return process is { HasExited: true };
            }
        }

        internal bool HasPartialOutput => fragmented && wroteFrame
            && new FileInfo(outputPath.PartialPath) is { Exists: true, Length: > 0 };

        internal static FfmpegVideoEncoder Start(
            RecordSettings settings,
            RecordOutputPath outputPath,
            int width,
            int height,
            int sampleRate = 0,
            int channels = 0)
        {
            if (sampleRate > 0 && (channels is not (1 or 2) || settings.Format == "gif"))
                throw new InvalidOperationException("FFmpeg recording audio requires mono or stereo input and MP4 or WebM output.");

            var spec = FfmpegEncoderSelector.Select(settings.Format, settings.Crf, width, height);
            try
            {
                return new(spec, outputPath, width, height, settings, sampleRate, channels);
            }
            catch
            {
                outputPath.DeleteTemporaryFiles();
                throw;
            }
        }

        internal void WriteFrame(NativeArray<byte> frame, ReadOnlySpan<float> audio = default)
        {
            var runningProcess = GetRunningProcess();
            Volatile.Write(ref writeStarted, Stopwatch.GetTimestamp());
            try
            {
                if (avi != null)
                    avi.WriteFrame(frame.AsReadOnlySpan(), audio);
                else
                    runningProcess.StandardInput.BaseStream.Write(frame.AsReadOnlySpan());
                wroteFrame = true;
            }
            finally
            {
                Volatile.Write(ref writeStarted, 0);
            }
        }

        internal void Finish(ReadOnlySpan<float> finalSamples = default)
        {
            var runningProcess = GetRunningProcess();
            Volatile.Write(ref writeStarted, Stopwatch.GetTimestamp());
            try
            {
                if (!finalSamples.IsEmpty)
                    avi!.WriteAudio(finalSamples);
                runningProcess.StandardInput.Close();
            }
            finally
            {
                Volatile.Write(ref writeStarted, 0);
            }
            WaitForSuccessfulExit(runningProcess, "video encoding");
            ClearProcess(runningProcess);
            runningProcess.Dispose();

            if (spec.IsGif)
                FinishGif();
            else
                CompleteOutput(outputPath.PartialPath);
        }

        /// <summary>Finds FFmpeg's own explanation for a pipe that broke because FFmpeg exited.</summary>
        internal Exception FindCause(Exception exception)
        {
            Process? exited;
            lock (processGate)
                exited = aborted ? null : process;
            if (exception is not IOException || exited == null)
                return exception;

            try
            {
                WaitForSuccessfulExit(exited, "video encoding", timeoutMilliseconds: 5000);
                return exception;
            }
            catch (Exception cause)
            {
                return cause;
            }
        }

        internal void Abort()
        {
            Process? runningProcess;
            lock (processGate)
            {
                if (finished || aborted)
                    return;

                aborted = true;
                runningProcess = process;
            }

            if (runningProcess == null)
                return;

            // killing first unblocks a writer stuck in the stdin pipe during editor shutdown.
            try
            {
                if (!runningProcess.HasExited)
                    runningProcess.Kill();
            }
            catch { }
        }

        public void Dispose()
        {
            Abort();
            Process? runningProcess;
            lock (processGate)
            {
                runningProcess = process;
                process = null;
            }

            runningProcess?.Dispose();
            outputPath.DeleteTemporaryFiles(preservePartial: HasPartialOutput);
        }

        Process StartPrimaryProcess(int width, int height, int frameRate, string? audioCodec)
        {
            var arguments = new List<string>
            {
                "-hide_banner",
                "-nostdin",
                "-loglevel", "warning",
                "-y",
            };
            arguments.AddRange(spec.PreInputArguments);
            if (audioCodec == null)
                arguments.AddRange(new[]
                {
                    "-f", "rawvideo",
                    "-pixel_format", "rgba",
                    "-video_size", $"{width}x{height}",
                    "-framerate", frameRate.ToString(),
                    "-i", "pipe:0",
                    "-an",
                });
            else
                arguments.AddRange(new[]
                {
                    "-f", "avi", "-i", "pipe:0",
                    "-c:a", audioCodec, "-b:a", outputPath.IsMp4 ? "192k" : "160k",
                    "-ar", "48000", "-ac", "2",
                });

            arguments.AddRange(new[] { "-vf", spec.InputFilter });
            arguments.AddRange(spec.CodecArguments);
            if (fragmented)
            {
                // publish self-contained keyframe groups instead of relying on a final MP4 index.
                arguments.AddRange(new[]
                {
                    "-g", (frameRate * 2).ToString(),
                    "-movflags", "+frag_keyframe+delay_moov+default_base_moof",
                    "-flush_packets", "1",
                });
            }
            else if (outputPath.IsMp4)
                arguments.AddRange(new[] { "-movflags", "+faststart" });

            arguments.Add(spec.IsGif ? outputPath.IntermediatePath : outputPath.PartialPath);

            var startInfo = CreateStartInfo(arguments, redirectInput: true);
            var startedProcess = Process.Start(startInfo)
                                 ?? throw new InvalidOperationException("FFmpeg did not start.");
            startedProcess.ErrorDataReceived += OnErrorDataReceived;
            startedProcess.BeginErrorReadLine();
            SetBackgroundPriority(startedProcess);

            return startedProcess;
        }

        void FinishGif()
        {
            RunProcess(
                "GIF palette generation",
                new[]
                {
                    "-hide_banner", "-nostdin", "-loglevel", "warning", "-y",
                    "-i", outputPath.IntermediatePath,
                    "-vf", "palettegen=stats_mode=full:reserve_transparent=0",
                    outputPath.PalettePath,
                }
            );
            RunProcess(
                "GIF palette application",
                new[]
                {
                    "-hide_banner", "-nostdin", "-loglevel", "warning", "-y",
                    "-i", outputPath.IntermediatePath,
                    "-i", outputPath.PalettePath,
                    "-lavfi", "paletteuse=dither=sierra2_4a",
                    "-loop", "0",
                    outputPath.PartialPath,
                }
            );
            CompleteOutput(outputPath.PartialPath);
        }

        void OnErrorDataReceived(object sender, DataReceivedEventArgs eventArgs)
        {
            if (string.IsNullOrWhiteSpace(eventArgs.Data))
                return;

            lock (diagnosticGate)
            {
                var remaining = MaximumDiagnosticCharacters - diagnostic.Length;
                if (remaining <= 0)
                    return;

                if (eventArgs.Data.Length >= remaining)
                    diagnostic.Append(eventArgs.Data, 0, remaining);
                else
                    diagnostic.AppendLine(eventArgs.Data);
            }
        }

        string GetDiagnostic()
        {
            lock (diagnosticGate)
                return diagnostic.ToString();
        }

        void ClearDiagnostic()
        {
            lock (diagnosticGate)
                diagnostic.Clear();
        }

        void RunProcess(string operation, IReadOnlyList<string> arguments)
        {
            using var child = Process.Start(CreateStartInfo(arguments, redirectInput: false))
                              ?? throw new InvalidOperationException($"FFmpeg did not start for {operation}.");
            ClearDiagnostic();
            child.ErrorDataReceived += OnErrorDataReceived;
            child.BeginErrorReadLine();
            SetBackgroundPriority(child);
            if (!TrySetProcess(child))
            {
                try { child.Kill(); }
                catch { }

                throw new InvalidOperationException("FFmpeg encoding was aborted.");
            }

            try
            {
                WaitForSuccessfulExit(child, operation);
            }
            finally
            {
                ClearProcess(child);
            }
        }

        Process GetRunningProcess()
        {
            lock (processGate)
            {
                if (aborted)
                    throw new InvalidOperationException("FFmpeg encoding was aborted.");

                return process
                       ?? throw new InvalidOperationException("FFmpeg is no longer running.");
            }
        }

        bool TrySetProcess(Process value)
        {
            lock (processGate)
            {
                if (aborted || finished)
                    return false;

                process = value;
                return true;
            }
        }

        void ClearProcess(Process value)
        {
            lock (processGate)
                if (ReferenceEquals(process, value))
                    process = null;
        }

        void CompleteOutput(string source)
        {
            lock (processGate)
            {
                if (aborted)
                    throw new InvalidOperationException("FFmpeg encoding was aborted.");

                MoveCompletedFile(source, outputPath.AbsolutePath);
                finished = true;
            }
        }

        static void SetBackgroundPriority(Process value)
        {
            try { value.PriorityClass = ProcessPriorityClass.BelowNormal; } // protect editor responsiveness under software encoding load
            catch { }
        }

        static ProcessStartInfo CreateStartInfo(IReadOnlyList<string> arguments, bool redirectInput)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = FfmpegExecutable.Path,
                UseShellExecute = false,
                RedirectStandardInput = redirectInput,
                RedirectStandardOutput = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);

            return startInfo;
        }

        void WaitForSuccessfulExit(Process process, string operation, int timeoutMilliseconds = ProcessTimeoutMilliseconds)
        {
            if (!process.HasExited && !process.WaitForExit(timeoutMilliseconds))
            {
                try { process.Kill(); }
                catch { }

                throw new TimeoutException($"FFmpeg timed out during {operation}.");
            }

            process.WaitForExit();
            if (process.ExitCode == 0)
                return;

            var detail = FfmpegEncoderProbe.CondenseDiagnostic(GetDiagnostic(), "No FFmpeg diagnostic was produced.");
            throw new InvalidOperationException(
                $"FFmpeg failed during {operation} with exit code {process.ExitCode}: {detail}"
            );
        }

        static void MoveCompletedFile(string source, string destination)
        {
            if (!File.Exists(source) || new FileInfo(source).Length == 0)
                throw new InvalidOperationException("FFmpeg completed without producing a video file.");

            File.Move(source, destination);
        }
    }
}
