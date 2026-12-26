#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Conduit;
using NUnit.Framework;
using Unity.Collections;

public sealed partial class ConduitMcpToolsTests
{
    [TestCase("x264", 2, false)]
    [TestCase("webm", 1, false)]
    [TestCase("x264", 2, true)]
    public void RecordingEncoder_DecodesUprightVideoAndResampledAudio(string format, int channels, bool interrupt)
    {
        RequireRecordingCodecs(format);
        const int width = 64, height = 48, fps = 25, rate = 44100;
        var root = Path.Combine(Path.GetTempPath(), "conduit-av-" + Guid.NewGuid().ToString("N"));
        var output = RecordOutputPath.Allocate(root, format);
        try
        {
            var settings = new RecordSettings("game_view", 1, interrupt, fps, 1, format, 23);
            var pixels = new byte[width * height * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i + (i < pixels.Length / 2 ? 0 : 2)] = 255;
                pixels[i + 3] = 255;
            }

            var audio = new float[2 * channels * rate / fps];
            for (int i = 0; i < audio.Length / channels; ++i)
            {
                audio[i * channels] = (float)(0.5 * Math.Sin(i * 2 * Math.PI * 250 / rate));
                if (channels == 2)
                    audio[i * channels + 1] = (float)(0.2 * Math.Sin(i * 2 * Math.PI * 500 / rate));
            }

            using (var frame = new NativeArray<byte>(pixels, Allocator.Persistent))
            using (var encoder = FfmpegVideoEncoder.Start(settings, output, width, height, rate, channels))
            {
                // Native rendering can deliver two frames of audio together after an empty slice.
                encoder.WriteFrame(frame);
                encoder.WriteFrame(frame, audio);
                for (int i = 2; i < (interrupt ? 10 : 1) * fps; ++i)
                    encoder.WriteFrame(frame, audio.AsSpan(0, audio.Length / 2));
                if (interrupt)
                    encoder.Abort();
                else
                    encoder.Finish();
            }

            Assert.That(File.Exists(output.AbsolutePath), Is.EqualTo(!interrupt));
            Assert.That(File.Exists(output.PartialPath), Is.EqualTo(interrupt));
            var video = Path.Combine(root, "decoded.rgba");
            var sound = Path.Combine(root, "decoded.pcm");
            DecodeRecording(output, interrupt, video, sound);

            var decoded = File.ReadAllBytes(video);
            Assert.That(decoded.Length, Is.EqualTo(pixels.Length * fps));
            Assert.That(decoded[2], Is.GreaterThan(decoded[0]), "top row should be blue");
            Assert.That(decoded[pixels.Length - 4], Is.GreaterThan(decoded[pixels.Length - 2]), "bottom row should be red");

            var samples = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(sound).AsSpan());
            Assert.That(samples.Length / 2, Is.EqualTo(48000).Within(1024));
            double left = 0, right = 0;
            for (int i = 0; i < samples.Length; i += 2)
            {
                left += samples[i] * samples[i];
                right += samples[i + 1] * samples[i + 1];
            }
            Assert.That(right / samples.Length, Is.GreaterThan(0.001), "audio should not be silent");
            Assert.That(left / right, Is.EqualTo(channels == 2 ? 6.25 : 1).Within(0.5));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class RecordingPulse
    {
        internal static bool Active;

        static void ReadAudio(Span<float> samples)
        {
            if (Active)
                for (int i = 0; i < samples.Length; i += 2)
                    samples[i + 1] = samples[i] = (float)(0.6 * Math.Sin(Math.PI * i / 48));
        }
    }

    [Test]
    public void RecordingEncoder_AudioPulseStartsWithTheFlashAfterFractionalFrameIntervals()
    {
        RequireRecordingCodecs("x264");
        const int fps = 59, width = 32, height = 32;
        var root = Path.Combine(Path.GetTempPath(), "conduit-sync-" + Guid.NewGuid().ToString("N"));
        var output = RecordOutputPath.Allocate(root, "x264");
        try
        {
            var settings = new RecordSettings("game_view", 1, true, fps, 1, "x264", 23);
            var hooks = RecordingHooks.Discover(new[] { typeof(RecordingPulse) });
            using var audio = RecordingAudio.Start(settings, hooks, true);
            using var samples = new NativeArray<float>(audio.SlotCapacity, Allocator.Persistent);
            using var pixels = new NativeArray<byte>(width * height * 4, Allocator.Persistent);
            using (var encoder = FfmpegVideoEncoder.Start(settings, output, width, height, audio.SampleRate, audio.Channels))
            {
                for (int frame = 0; frame < fps; frame++)
                {
                    RecordingPulse.Active = frame is >= 41 and < 44;
                    pixels.AsSpan().Fill(RecordingPulse.Active ? byte.MaxValue : byte.MinValue);
                    var count = audio.Capture(frame, samples);
                    encoder.WriteFrame(pixels, samples.AsReadOnlySpan()[..count]);
                }
                encoder.Finish();
            }

            var video = Path.Combine(root, "flash.rgba");
            var sound = Path.Combine(root, "pulse.pcm");
            DecodeRecording(output, false, video, sound);
            var images = File.ReadAllBytes(video);
            var flash = 0;
            while (flash < images.Length && images[flash] < 128)
                flash += pixels.Length; // compare the red channel, not the opaque alpha byte
            Assert.That(flash, Is.LessThan(images.Length));
            var decoded = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(sound).AsSpan());
            var pulse = 0;
            while (pulse < decoded.Length && Math.Abs(decoded[pulse]) < 0.1f)
                pulse++;
            Assert.That(pulse, Is.LessThan(decoded.Length));
            var imageTime = (double)(flash / pixels.Length) / fps;
            var audioTime = (double)(pulse / 2) / audio.SampleRate;
            Assert.That(audioTime, Is.EqualTo(imageTime).Within(0.5 / fps));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void RecordingEncoder_InvalidStereoBlockPublishesNoMovie()
    {
        RequireRecordingCodecs("x264");
        var root = Path.Combine(Path.GetTempPath(), "conduit-av-" + Guid.NewGuid().ToString("N"));
        var output = RecordOutputPath.Allocate(root, "x264");
        try
        {
            var settings = new RecordSettings("game_view", 1, true, 30, 1, "x264", 23);
            using (var frame = new NativeArray<byte>(64 * 64 * 4, Allocator.Persistent))
            using (var encoder = FfmpegVideoEncoder.Start(settings, output, 64, 64, 48000, 2))
                Assert.Throws<InvalidOperationException>(() => encoder.WriteFrame(frame, new float[1]));

            Assert.That(File.Exists(output.AbsolutePath), Is.False);
            Assert.That(File.Exists(output.PartialPath), Is.False);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void RecordingEncoder_ExplainsWhyFfmpegExited()
    {
        RequireRecordingCodecs("x264");
        var root = Path.Combine(Path.GetTempPath(), "conduit-av-" + Guid.NewGuid().ToString("N"));
        var output = RecordOutputPath.Allocate(root, "x264");
        Directory.Delete(root, recursive: true); // FFmpeg cannot create its output and exits
        var settings = new RecordSettings("game_view", 1, true, 30, 1, "x264", 23, audio: false);
        using var frame = new NativeArray<byte>(64 * 64 * 4, Allocator.Persistent);
        using var encoder = FfmpegVideoEncoder.Start(settings, output, 64, 64);

        var broken = Assert.Throws<IOException>(() =>
        {
            for (int i = 0; i < 1000; i++)
            {
                encoder.WriteFrame(frame);
                System.Threading.Thread.Sleep(10);
            }
        });
        Assert.That(encoder.FindCause(broken!).Message, Does.Contain(output.PartialPath));
    }

    static void RequireRecordingCodecs(string format)
    {
        try
        {
            FfmpegEncoderSelector.Select(format, 23);
            FfmpegEncoderProbe.RequireAudio(format == "webm" ? "libopus" : "aac");
        }
        catch (InvalidOperationException exception)
        {
            Assert.Ignore(exception.Message);
        }
    }

    static void DecodeRecording(RecordOutputPath movie, bool interrupted, string video, string audio)
    {
        var start = new ProcessStartInfo
        {
            FileName = FfmpegExecutable.Path,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (interrupted)
        {
            // Only the first complete fragment is guaranteed after an abrupt stop.
            start.ArgumentList.Add("-t");
            start.ArgumentList.Add("1");
        }
        var arguments = new[]
        {
            "-nostdin", "-v", "error", "-i", interrupted ? movie.PartialPath : movie.AbsolutePath,
            "-map", "0:v:0", "-pix_fmt", "rgba", "-f", "rawvideo", video,
            "-map", "0:a:0", "-f", "f32le", audio,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var decoder = Process.Start(start)!;
        var error = decoder.StandardError.ReadToEndAsync();
        if (!decoder.WaitForExit(15_000))
        {
            decoder.Kill();
            Assert.Fail("Timed out decoding the recording.");
        }
        Assert.That(decoder.ExitCode, Is.Zero, error.GetAwaiter().GetResult());
    }
}
