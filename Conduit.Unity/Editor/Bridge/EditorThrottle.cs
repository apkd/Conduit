#nullable enable

using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class EditorThrottle
    {
        const string ModeKey = "InteractionMode";
        const string IdleKey = "ApplicationIdleTime";
        const int NoThrottling = 1;
        const int MonitorRefreshRate = 2;
        const int Custom = 3;
        static readonly Action? apply = typeof(EditorApplication)
            .GetMethod("UpdateInteractionModeSettings", BindingFlags.Static | BindingFlags.NonPublic)
            ?.CreateDelegate(typeof(Action)) as Action;
        // the public setter broadcasts temporary values to listeners that could sync preferences mid-override
        static readonly Action<string, int>? setInt = typeof(EditorPrefs)
            .GetMethod("SetInt_Internal", BindingFlags.Static | BindingFlags.NonPublic)
            ?.CreateDelegate(typeof(Action<string, int>)) as Action<string, int>;

        static (int mode, int idle)? applied;
        static (int? mode, int? idle) saved;
        static bool invalidated;
        static bool unavailableWarningShown;

        internal static void Invalidate() => invalidated = true;

        /// <summary>
        /// Puts the user's preferences back as soon as Unity has applied the test framework's No Throttling.
        /// Editors and import workers each save their own copy of all preferences. If one of them reads
        /// No Throttling during a run, it can write it back long after the run.
        /// </summary>
        internal static void BeforeTestRun()
        {
            var (mode, idle) = (Read(ModeKey), Read(IdleKey));
            if ((mode, idle) != (NoThrottling, 0))
                EditorPump.Update += PutBack;

            void PutBack()
            {
                if ((Read(ModeKey), Read(IdleKey)) == (NoThrottling, 0))
                {
                    Write(EditorPrefs.SetInt, ModeKey, mode);
                    Write(EditorPrefs.SetInt, IdleKey, idle);
                }
                else if (ConduitToolRunner.IsTestRunnerActive())
                    return;

                EditorPump.Update -= PutBack;
            }
        }

        internal static void Update(EditorIdleCloseState state, double now, bool hasInput)
        {
            var settings = ConduitSettings.instance;
            // the test framework saves missing Default keys as zeroes and writes them back
            // after RunFinished. explicit No Throttling and Custom use different mode IDs.
            var preferences = (mode: Read(ModeKey), idle: Read(IdleKey));
            bool repair = preferences == (0, 0);
            if (!settings.ThrottleAgentEditors && !repair)
            {
                Restore();
                return;
            }

            if (ConduitToolRunner.IsTestRunnerActive())
            {
                Invalidate();
                return;
            }

            if (repair)
            {
                EditorPrefs.DeleteKey(ModeKey);
                EditorPrefs.DeleteKey(IdleKey);
                preferences = default;
                applied = null;
                apply?.Invoke();
                if (!settings.ThrottleAgentEditors)
                    return;
            }

            if (!hasInput || apply == null || setInt == null)
            {
                if (!unavailableWarningShown)
                {
                    unavailableWarningShown = true;
                    ConduitDiagnostics.Warn("Agent throttling requires Unity's Editor input and interaction mode hooks.");
                }
                return;
            }

            (int mode, int idle) target = state.UseAgentThrottle(now, settings.UserInputGraceSeconds)
                ? (Custom, settings.AgentIdleMilliseconds)
                : (MonitorRefreshRate, MonitorIdleMilliseconds());
            if (!invalidated && applied == target && saved == preferences)
                return;

            // unity samples both keys synchronously. restore even missing keys before returning
            // to the editor loop, without applying again or waiting for a clean shutdown.
            try
            {
                setInt(ModeKey, target.mode);
                setInt(IdleKey, target.idle);
                apply();
            }
            finally
            {
                Write(setInt, ModeKey, preferences.mode);
                Write(setInt, IdleKey, preferences.idle);
            }
            applied = target;
            saved = preferences;
            invalidated = false;

            static int MonitorIdleMilliseconds()
            {
                var rate = Screen.currentResolution.refreshRateRatio.value;
                return rate > 0 ? (int)Math.Min(1000, 1000 / rate) : 16;
            }
        }

        static int? Read(string key) => EditorPrefs.HasKey(key) ? EditorPrefs.GetInt(key) : null;

        static void Write(Action<string, int> set, string key, int? value)
        {
            if (value is int number)
                set(key, number);
            else
                EditorPrefs.DeleteKey(key);
        }

        internal static void Restore()
        {
            if (applied == null || ConduitToolRunner.IsTestRunnerActive())
                return;

            apply!(); // use the latest General preferences, including edits made during the override
            applied = null;
        }
    }
}
