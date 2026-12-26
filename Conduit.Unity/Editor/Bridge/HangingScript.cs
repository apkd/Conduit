#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
    /// <summary>
    /// Finds and stops project code that keeps Unity's main thread busy in Play Mode, for example with an endless loop.
    /// The main thread cannot answer then, so the bridge threads ask here.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class HangingScript
    {
        static readonly TimeSpan minimumDuration = TimeSpan.FromSeconds(2.5);
        // a slow frame ends by itself, and Play Mode can pause normally then
        static readonly TimeSpan promptDelay = TimeSpan.FromSeconds(10);
        static readonly TimeSpan confirmationWindow = TimeSpan.FromSeconds(20);
        static readonly TimeSpan retryInterval = TimeSpan.FromMilliseconds(250);
        // Unity can need a while for normal work after a script was stopped. a longer silence means that the next script hangs.
        static readonly TimeSpan nextScriptDelay = TimeSpan.FromSeconds(2);
        static readonly TimeSpan giveUpDelay = TimeSpan.FromSeconds(10);
        static ThreadAborter aborter = null!;
        static volatile bool playing;
        static volatile Interruption? interruption;
        static long prompted;

        /// <summary>How long a script seems to hang, or null.</summary>
        internal static TimeSpan? Duration
            => playing && !SnippetWatchdog.IsSnippetRunning && !IsImporting && EditorWake.SecondsSinceUpdate >= minimumDuration.TotalSeconds
                ? TimeSpan.FromSeconds(EditorWake.SecondsSinceUpdate)
                : null;

        static bool IsImporting => BridgeCommandKinds.IsAssetImport(ActiveCommand);
        static BridgeCommandKind ActiveCommand => BridgeCommandKinds.Parse(ConduitToolRunner.GetActiveCommandType() ?? "");

        internal static void Initialize()
        {
            aborter = new();
            EditorPump.Update += OnUpdate;
            OnUpdate();
            // Unity runs scripts before the next update when it enters or leaves Play Mode
            EditorApplication.playModeStateChanged += static change => playing = change != PlayModeStateChange.EnteredEditMode;
            Application.logMessageReceived += OnLog;
        }

        /// <summary>The first call only asks for a confirmation. Returns an empty result if no script hangs.</summary>
        internal static async Task<BridgeCommandResult> StopAsync()
        {
            while (Duration < promptDelay)
                await Task.Delay(retryInterval).ConfigureAwait(false);
            if (Duration is not { } duration)
                return BridgeCommandResult.Success();

            var now = Stopwatch.GetTimestamp();
            var previous = Interlocked.Exchange(ref prompted, now);
            if (previous == 0 || Elapsed(previous) > confirmationWindow)
                return BridgeCommandResult.Error(
                    $"A script has kept Unity busy for {duration.TotalSeconds:0} seconds in Play Mode. "
                    + $"To stop it with an exception and pause Play Mode, repeat this call within {confirmationWindow.TotalSeconds:0} seconds.");

            prompted = 0;
            // explains the exception in the Console, and makes a test fail that would hide the exception
            UnityEngine.Debug.LogError($"Conduit stops a script that has kept Unity busy for {duration.TotalSeconds:0} seconds.");
            // an earlier attempt that gave up is still valid until the next update
            var current = interruption ??= new();
            Volatile.Write(ref current.Progress, now);
            aborter.Allow();
            while (!current.Finished.Task.IsCompleted)
            {
                var silence = Elapsed(Volatile.Read(ref current.Progress));
                if (silence >= giveUpDelay)
                    return BridgeCommandResult.Error(
                        $"{current.Describe()}Unity is still busy, but not with C# code that MCP can stop. "
                        + (ThreadAborter.StopsLoops
                            ? "It may wait for a Burst job. The script stops when that ends. "
                            : "In Unity 7, MCP can only stop scripts that wait, not endless loops. ")
                        + "If it does not end, call `restart` to close the Editor.");
                if (current.Scripts.Count == 0 || silence >= nextScriptDelay)
                    aborter.Send();
                await Task.WhenAny(current.Finished.Task, Task.Delay(retryInterval)).ConfigureAwait(false);
            }
            return await current.Finished.Task.ConfigureAwait(false);
        }

        static void OnUpdate()
        {
            Volatile.Write(ref prompted, 0); // the script that the confirmation is about has returned
            playing = EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPlaying;
            if (interruption is not { } current)
                return;

            var unknown = aborter.Disallow() && current.Scripts.Count == 0;
            if (unknown && !current.IsTest && EditorApplication.isPlaying && !EditorApplication.isPaused)
            {
                // .NET raises the exception of an async void method after this update. the method must not hang again before that.
                EditorApplication.isPaused = true;
                current.WaitsForLog = true;
                return;
            }
            if (unknown || current.WaitsForLog && current.Scripts.Count == 0)
                current.Scripts.Add("a script"); // a test framework or a job can catch the exception

            // Unity runs some scripts even while paused, for example OnGUI. they can hang again until it has left Play Mode.
            if (EditorApplication.isPlaying && EditorApplication.isPaused && !current.WaitsForLog)
            {
                EditorApplication.isPlaying = false;
                current.LeavesPlayMode = true;
                Volatile.Write(ref current.Progress, Stopwatch.GetTimestamp());
                aborter.Allow();
                return;
            }

            interruption = null;
            string result;
            if (current.IsTest)
                result = "MCP stopped the hanging test. The test run reports it as failed.";
            else if (current.LeavesPlayMode)
                result = current.Describe() + "The script also runs while Play Mode is paused, so Unity left Play Mode.";
            else if (EditorApplication.isPlaying)
            {
                EditorApplication.isPaused = true;
                result = $"{current.Describe()}Play Mode is paused. {EditorModeTransition.ResumeHint}";
            }
            else
                result = current.Describe() + "Unity is in Edit Mode.";
            current.Finished.TrySetResult(BridgeCommandResult.Success(result));
        }

        // Unity logs the exception when it arrives at native code. that is the earliest point at which other scripts are safe from it.
        static void OnLog(string message, string stackTrace, LogType type)
        {
            if (interruption is not { } current || type != LogType.Exception || !IsAbort())
                return;

            aborter.Disallow();
            var frames = BridgeExceptionFormatter.SimplifyStackTrace(stackTrace)?.Split('\n') ?? new[] { "a script" };
            // the exception often arrives in a library method that the script calls. only project code has a location.
            var frame = Array.Find(frames, static frame => frame.EndsWith(")", StringComparison.Ordinal)) ?? frames[0];
            current.Scripts.Add(Regex.Replace(frame, @"^(\S+)(?= \(|$)", "`$1`"));
            Volatile.Write(ref current.Progress, Stopwatch.GetTimestamp());
            aborter.Allow();

            bool IsAbort()
                => message.StartsWith(nameof(ThreadAbortException), StringComparison.Ordinal)
                   || message.StartsWith(nameof(ThreadInterruptedException), StringComparison.Ordinal);
        }

        static TimeSpan Elapsed(long since) => TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - since) / (double)Stopwatch.Frequency);

        sealed class Interruption
        {
            internal readonly TaskCompletionSource<BridgeCommandResult> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly List<string> Scripts = new();
            // the run can end before the next update, or stay in Unity's Test Runner for a while after it was cancelled
            internal readonly bool IsTest = BridgeCommandKinds.IsTest(ActiveCommand);
            internal long Progress = Stopwatch.GetTimestamp();
            internal bool LeavesPlayMode;
            internal bool WaitsForLog;

            internal string Describe()
                => string.Concat(Scripts
                    .GroupBy(static script => script)
                    .Select(static group => $"MCP stopped {group.Key}{(group.Count() > 1 ? $" {group.Count()} times" : "")}.\n"));
        }
    }
}
