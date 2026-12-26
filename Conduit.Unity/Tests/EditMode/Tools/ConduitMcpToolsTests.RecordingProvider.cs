#nullable enable

using System;
using Conduit;
using NUnit.Framework;
using Unity.Collections;

public sealed partial class ConduitMcpToolsTests
{
    static class RecordingFilter
    {
        static bool ShouldCaptureFrame() => false;
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class RecordingMix
    {
        internal static int Position;

        static void BeginAudio(int frameRate, bool fixedStep) => Position = 0;

        static void ReadAudio(Span<float> samples)
        {
            for (int i = 0; i < samples.Length; i += 2)
            {
                samples[i] = Position++;
                samples[i + 1] = -samples[i];
            }
        }

        static void EndAudio() => Position = -1;
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class SometimesSilent
    {
        internal static bool Silent;
        static void ReadAudio(Span<float> samples)
        {
            if (!Silent)
                samples.Fill(0.25f);
        }
    }

    static class InvalidReader
    {
        static void ReadAudio(float[] samples) { }
    }

    static class UnpairedReader
    {
        static void ReadAudio(Span<float> samples) { }
        static void BeginAudio(int frameRate, bool fixedStep) { }
    }

    [Test]
    public void RecordingProvider_DiscoversOptionalNonPublicGameHooks()
    {
        var filtered = RecordingHooks.Discover(new Type?[] { null, typeof(RecordingFilter) });
        Assert.That(filtered.ShouldCaptureFrame!(), Is.False);
        Assert.That(filtered.ReadAudio, Is.Null);

        var mixed = RecordingHooks.Discover(new[] { typeof(RecordingMix) });
        Assert.That(mixed.ShouldCaptureFrame, Is.Null);
        mixed.BeginAudio!(60, true);
        var stereo = new float[4];
        mixed.ReadAudio!(stereo);
        mixed.ReadAudio(stereo);
        Assert.That(stereo, Is.EqualTo(new float[] { 2, -2, 3, -3 }));
        mixed.EndAudio!();
        Assert.That(RecordingMix.Position, Is.Negative);
    }

    [TestCase(24)]
    [TestCase(59)]
    [TestCase(60)]
    [TestCase(144)]
    public void RecordingAudio_SampleClockDoesNotDriftAcrossLongMovies(int fps)
    {
        long samples = 0;
        var frames = 8 * 3600 * fps + fps / 3;
        for (long i = 0; i < frames; i++)
            samples += RecordingAudio.FloatCount(i, fps);
        Assert.That(samples, Is.EqualTo(2 * (frames * 48000L / fps)));
    }

    [Test]
    public void RecordingAudio_RealTimeHoldsUseFreshBlocksEvenAcrossWraparound()
    {
        var hooks = RecordingHooks.Discover(new[] { typeof(RecordingMix) });
        var settings = new RecordSettings("game_view", 30, false, 59, 1, "webm", 23);
        using var audio = RecordingAudio.Start(settings, hooks, true);
        int position = 0;
        for (int first = 0; first < 20 * settings.FrameRate; first += 5)
        {
            for (var i = first; i < first + 5; i++)
                audio.ScheduleRealtime(i);
            for (var i = first; i < first + 5; i++)
            {
                var samples = audio.RealtimeFrame(i);
                Assert.That(samples[0], Is.EqualTo(position));
                position += samples.Length / 2;
                Assert.That(samples[^1], Is.EqualTo(1 - position));
                audio.FramesWritten(i + 1);
            }
        }
        Assert.That(position, Is.EqualTo(20 * 48000));
    }

    [Test]
    public void RecordingAudio_SilenceDoesNotReplayAReusedSlot()
    {
        var hooks = RecordingHooks.Discover(new[] { typeof(SometimesSilent) });
        var settings = new RecordSettings("game_view", null, true, 60, 1, "x264", 23);
        using var audio = RecordingAudio.Start(settings, hooks, true);
        using var samples = new NativeArray<float>(audio.SlotCapacity, Allocator.Temp);
        SometimesSilent.Silent = false;
        audio.Capture(0, samples);
        Assert.That(samples[0], Is.Positive);
        SometimesSilent.Silent = true;
        var size = audio.Capture(1, samples);
        Assert.That(size, Is.Positive);
        Assert.That(samples.GetSubArray(0, size).ToArray(), Is.All.Zero);
    }

    [TestCase("x264", true, false)]
    [TestCase("webm", false, true)]
    [TestCase("gif", true, true)]
    public void RecordingAudio_SilentModesNeverStartTheProjectMixer(string format, bool playMode, bool enabled)
    {
        RecordingMix.Position = 123;
        var hooks = RecordingHooks.Discover(new[] { typeof(RecordingMix) });
        using (var audio = RecordingAudio.Start(new("game_view", 1, true, 60, 1, format, 23, enabled), hooks, playMode))
            Assert.That(audio.SampleRate, Is.Zero);
        Assert.That(RecordingMix.Position, Is.EqualTo(123));
    }

    [TestCase(typeof(InvalidReader))]
    [TestCase(typeof(UnpairedReader))]
    public void RecordingProvider_RejectsInvalidHooksBeforeCapture(Type candidate)
        => Assert.Throws<ToolInputException>(() => RecordingHooks.Discover(new[] { candidate }));

    [Test]
    public void RecordingProvider_RejectsAmbiguousProjectsRatherThanPickingTheFirst()
        => Assert.Throws<ToolInputException>(() =>
            RecordingHooks.Discover(new[] { typeof(RecordingMix), typeof(RecordingFilter) }));
}
