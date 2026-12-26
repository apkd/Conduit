#nullable enable

using System;
using Unity.Collections;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    sealed class UnityRecordingAudio : IDisposable
    {
        internal int SampleRate { get; }
        internal int Channels { get; }
        internal int BlockFrames { get; }
        long renderedFrames;

#if MODULE_AUDIO
        static UnityRecordingAudio? active;
        readonly AudioSpeakerMode speakerMode;
        readonly bool restoreMute;
        bool configurationChanged;

        UnityRecordingAudio(AudioConfiguration config, bool muted)
        {
            SampleRate = config.sampleRate;
            BlockFrames = config.dspBufferSize;
            speakerMode = config.speakerMode;
            Channels = speakerMode == AudioSpeakerMode.Mono ? 1 : 2;
            restoreMute = muted;
        }

        internal static UnityRecordingAudio? TryStart(out string reason)
        {
            // Starting twice logs a native Unity error even when the caller handles the false return.
            if (active != null)
            {
                reason = "The Unity audio renderer is already recording.";
                return null;
            }

            try
            {
                if (SerializedProjectSettingsProvider.ReadFile("ProjectSettings/AudioManager.asset", "m_DisableAudio") is "true" or "1")
                {
                    reason = "Unity audio is disabled in Project Settings.";
                    return null;
                }

                var config = AudioSettings.GetConfiguration();
                if (config.sampleRate <= 0 || config.dspBufferSize <= 0 || config.speakerMode is not (AudioSpeakerMode.Mono or AudioSpeakerMode.Stereo))
                {
                    reason = "Recording requires a mono or stereo Unity audio device with a valid sample rate.";
                    return null;
                }

                var audio = new UnityRecordingAudio(config, EditorUtility.audioMasterMute);
                if (!AudioRenderer.Start())
                {
                    reason = "Unity's audio renderer is already in use or unavailable on this device.";
                    return null;
                }

                // Start silences live output. Lift Game View mute only inside that interval.
                active = audio;
                AudioSettings.OnAudioConfigurationChanged += audio.OnConfigurationChanged;
                if (audio.restoreMute)
                    EditorUtility.audioMasterMute = false;
                reason = string.Empty;
                return audio;
            }
            catch (Exception exception)
            {
                active?.Dispose();
                reason = $"Unity audio capture could not start: {exception.Message}";
                return null;
            }
        }

        internal int Render(NativeArray<float> buffer)
        {
            if (active != this)
                throw new ObjectDisposedException(nameof(UnityRecordingAudio));
            try
            {
                var config = AudioSettings.GetConfiguration();
                if (configurationChanged || config.sampleRate != SampleRate
                    || config.dspBufferSize != BlockFrames || config.speakerMode != speakerMode)
                    throw new InvalidOperationException("Unity's audio configuration changed during recording.");

                var frames = AudioRenderer.GetSampleCountForCaptureFrame();
                if (frames < 0 || frames > buffer.Length / Channels)
                    throw new InvalidOperationException($"Unity requested an invalid audio frame size ({frames} samples per channel).");

                // Even a zero-length render carries fractional samples into the next frame.
                var count = frames * Channels;
                if (!AudioRenderer.Render(buffer.GetSubArray(0, count)))
                    throw new InvalidOperationException("Unity's audio renderer stopped during recording.");
                renderedFrames += frames;
                return count;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal float[]? Drain(long videoFrames, int frameRate)
        {
            // The final picture may end between two DSP blocks. Ask Unity for the next
            // complete block only at shutdown, then publish just the missing prefix.
            var missing = videoFrames * SampleRate / frameRate - renderedFrames;
            if (missing <= 0)
                return null;

            var delta = Time.captureDeltaTime;
            try
            {
                Time.captureDeltaTime = (BlockFrames + 0.5f) / SampleRate;
                using var buffer = new NativeArray<float>(2 * BlockFrames * Channels, Allocator.Temp);
                if (Render(buffer) < missing * Channels)
                    throw new InvalidOperationException("The Unity audio clock fell behind the video.");
                return buffer.AsReadOnlySpan()[..checked((int)missing * Channels)].ToArray();
            }
            finally
            {
                Time.captureDeltaTime = delta;
            }
        }

        void OnConfigurationChanged(bool deviceWasChanged)
        {
            configurationChanged = true;
            RestoreMute();
        }

        void RestoreMute()
        {
            if (restoreMute)
                EditorUtility.audioMasterMute = true;
        }

        public void Dispose()
        {
            if (active != this)
                return;
            active = null;
            AudioSettings.OnAudioConfigurationChanged -= OnConfigurationChanged;
            try { RestoreMute(); }
            finally { AudioRenderer.Stop(); }
        }
#else
        internal static UnityRecordingAudio? TryStart(out string reason)
        {
            reason = "The Unity audio module is not installed.";
            return null;
        }

        internal int Render(NativeArray<float> buffer) => throw new NotSupportedException();
        internal float[]? Drain(long videoFrames, int frameRate) => throw new NotSupportedException();
        public void Dispose() { }
#endif
    }
}
