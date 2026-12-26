#nullable enable

using System;
using System.Reflection;
using UnityEditor;
using UnityEditorInternal;

namespace Conduit
{
    /// <summary>The user's Profiler settings while a capture replaces them, kept across a domain reload.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class ProfilerUserSettings
    {
        const string StateKey = "Conduit.Profiler.UserSettings";
        const int DefaultFrameHistoryLength = 2000;
        static readonly MethodInfo? setMaxFrameHistoryLengthMethod = typeof(ProfilerDriver).GetMethod(
            "SetMaxFrameHistoryLength",
            BindingFlags.Static | BindingFlags.NonPublic
        );
        static readonly PropertyInfo? configuredFrameHistoryLengthProperty = Type
            .GetType("UnityEditor.Profiling.ProfilerUserSettings,UnityEditor.CoreModule")
            ?.GetProperty("frameCount", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        internal static void ReplaceForCapture(bool profileEditor, int frameHistoryLength)
        {
            SessionState.SetIntArray(
                StateKey,
                new[]
                {
                    ProfilerDriver.enabled ? 1 : 0,
                    ProfilerDriver.profileEditor ? 1 : 0,
                    configuredFrameHistoryLengthProperty?.GetValue(null) as int? ?? DefaultFrameHistoryLength,
                }
            );
            ProfilerDriver.enabled = false;
            ProfilerDriver.profileEditor = profileEditor;
            SetMaxFrameHistoryLength(frameHistoryLength);
        }

        internal static void Restore(bool resumeRecording)
        {
            if (SessionState.GetIntArray(StateKey, null) is not { Length: 3 } saved)
                return;

            ProfilerDriver.enabled = false;
            ProfilerDriver.profileEditor = saved[1] != 0;
            SetMaxFrameHistoryLength(saved[2]);
            ProfilerDriver.enabled = resumeRecording && saved[0] != 0;
            SessionState.EraseIntArray(StateKey);
        }

        [InitializeOnLoadMethod]
        static void RestoreAfterInterruptedCapture() => Restore(resumeRecording: true);

        static void SetMaxFrameHistoryLength(int frameCount)
            => setMaxFrameHistoryLengthMethod?.Invoke(null, new object[] { frameCount });
    }
}
