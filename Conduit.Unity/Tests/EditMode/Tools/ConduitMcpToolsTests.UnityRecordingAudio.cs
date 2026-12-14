#nullable enable

using Conduit;
using NUnit.Framework;
using Unity.Collections;
using UnityEditor;
using UnityEngine;

public sealed partial class ConduitMcpToolsTests
{
    [Test]
    public void UnityRecordingAudio_OnlyTheOwnerCanReleaseTheRendererAndRestoreMute()
    {
        var originalMute = EditorUtility.audioMasterMute;
        var originalDelta = Time.captureDeltaTime;
        try
        {
            EditorUtility.audioMasterMute = true;
            Time.captureDeltaTime = 1f / 60;
            using var audio = UnityRecordingAudio.TryStart(out var reason);
            if (audio == null)
            {
                Assert.That(reason, Is.Not.Empty);
                Assert.That(EditorUtility.audioMasterMute, Is.True);
                return;
            }

            using var competing = UnityRecordingAudio.TryStart(out var busy);
            Assert.That(competing, Is.Null);
            Assert.That(busy, Is.Not.Empty);
            Assert.That(EditorUtility.audioMasterMute, Is.False);

            var capacity = ((audio.SampleRate + 59) / 60 + audio.BlockFrames) * audio.Channels;
            using var buffer = new NativeArray<float>(capacity, Allocator.Temp);
            var written = audio.Render(buffer);
            Assert.That(written, Is.InRange(0, buffer.Length));
            Assert.That(written % audio.Channels, Is.Zero);
            var tail = audio.Drain(1, 60);
            Assert.That((tail?.Length ?? 0) + written, Is.EqualTo(audio.SampleRate / 60 * audio.Channels));

            audio.Dispose();
            Assert.That(EditorUtility.audioMasterMute, Is.True);
            using var next = UnityRecordingAudio.TryStart(out reason);
            Assert.That(next, Is.Not.Null, reason);
            audio.Dispose();
            Assert.That(EditorUtility.audioMasterMute, Is.False);
        }
        finally
        {
            Time.captureDeltaTime = originalDelta;
            EditorUtility.audioMasterMute = originalMute;
        }
    }
}
