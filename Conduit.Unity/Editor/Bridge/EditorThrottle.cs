#nullable enable

using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
    static class EditorThrottle
    {
        const string ModeKey = "InteractionMode";
        const string IdleKey = "ApplicationIdleTime";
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
                Write(ModeKey, preferences.mode);
                Write(IdleKey, preferences.idle);
            }
            applied = target;
            saved = preferences;
            invalidated = false;

            static int? Read(string key) => EditorPrefs.HasKey(key) ? EditorPrefs.GetInt(key) : null;

            static void Write(string key, int? value)
            {
                if (value is int number)
                    setInt!(key, number);
                else
                    EditorPrefs.DeleteKey(key);
            }

            static int MonitorIdleMilliseconds()
            {
                var rate = Screen.currentResolution.refreshRateRatio.value;
                return rate > 0 ? (int)Math.Min(1000, 1000 / rate) : 16;
            }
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
