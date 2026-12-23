#nullable enable

using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
    // a test run can reload the domain many times. its report must still cover the tests before each reload.
    sealed partial class ToolLogCapture
    {
        const string StateKey = "Conduit.TestLogs";
        const int MaximumSavedCharacters = 2 * 1024 * 1024;

        internal static void DiscardSaved() => SessionState.EraseString(StateKey);

        internal void SaveBeforeReload()
        {
            lock (gate)
            {
                var characters = 0;
                var state = new SavedTestLogs
                {
                    started = RunTestsTool.StartedTests.ToArray(),
                    scopes = activeTestScopes.ToArray(),
                    run = Save(testRunLogTarget),
                    active = activeTestLogTargets.Values.Select(Save).ToArray(),
                    completed = completedTestLogTargets.Select(Save).ToArray(),
                    entries = capturedLogEntries.Select(entry => new SavedEntry
                    {
                        message = (characters += entry.Message.Length + entry.StackTrace.Length) <= MaximumSavedCharacters
                            ? entry.Message : "*Log omitted, because a script reload interrupted a run with too many logs.*",
                        stack = characters <= MaximumSavedCharacters ? entry.StackTrace : string.Empty,
                        type = entry.LogType,
                        repeats = entry.RepeatCount,
                    }).ToArray(),
                };
                SessionState.SetString(StateKey, JsonUtility.ToJson(state));
            }

            static SavedTarget Save(CapturedLogTarget target) => new()
            {
                label = target.Label, failed = target.Failed, entries = target.EntryIndexes.ToArray(),
            };
        }

        internal void RestoreAfterReload()
        {
            var json = SessionState.GetString(StateKey, string.Empty);
            DiscardSaved();
            if (json.Length == 0)
                return;

            var state = JsonUtility.FromJson<SavedTestLogs>(json);
            lock (gate)
            {
                RunTestsTool.RestoreStartedTests(state.started);
                var indexes = new int[state.entries.Length];
                for (var index = 0; index < indexes.Length; index++)
                {
                    var entry = state.entries[index];
                    indexes[index] = capturedLogs.Add(entry.message, entry.stack, entry.type);
                    if (indexes[index] >= 0)
                        capturedLogEntries[indexes[index]].RepeatCount = entry.repeats;
                }

                activeTestScopes.AddRange(state.scopes);
                Restore(state.run, testRunLogTarget);
                foreach (var target in state.active)
                    activeTestLogTargets[target.label] = Restore(target, new(target.label));
                foreach (var target in state.completed)
                    completedTestLogTargets.Add(Restore(target, new(target.label)));

                CapturedLogTarget Restore(SavedTarget saved, CapturedLogTarget target)
                {
                    target.Failed = saved.failed;
                    foreach (var entry in saved.entries)
                        if (indexes[entry] >= 0)
                            target.AddEntryIndex(indexes[entry]);
                    return target;
                }
            }
        }

        [Serializable]
        sealed class SavedTestLogs
        {
            public string[] started = Array.Empty<string>();
            public string[] scopes = Array.Empty<string>();
            public SavedTarget run = new();
            public SavedTarget[] active = Array.Empty<SavedTarget>();
            public SavedTarget[] completed = Array.Empty<SavedTarget>();
            public SavedEntry[] entries = Array.Empty<SavedEntry>();
        }

        [Serializable]
        sealed class SavedTarget
        {
            public string label = string.Empty;
            public bool failed;
            public int[] entries = Array.Empty<int>();
        }

        [Serializable]
        sealed class SavedEntry
        {
            public string message = string.Empty;
            public string stack = string.Empty;
            public LogType type;
            public int repeats;
        }
    }
}
