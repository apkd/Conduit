#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
    /// <summary>
    /// Drives what suspended Edit Mode snippets wait for.
    /// An idle Editor runs continuations about 20 times per second, and frames and delayed calls sometimes not at all.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class SuspendedSnippets
    {
        const BindingFlags AnyVisibility = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // a snippet that polls for minutes must not occupy a processor core
        const double FastSecondsPerSnippet = 5;
        const double SecondsBetweenContinuations = 0.02;
        const double SecondsBetweenFrames = 0.01;

        static readonly List<(Task Execution, SnippetApis Apis, CancellationToken Cancellation)> snippets = new();
        static readonly Action? tick = Bind<Action>(typeof(EditorApplication), "SignalTick");
        static readonly Action? runDelayedCalls = Bind<Action>(typeof(EditorApplication), "Internal_CallDelayFunctions");
        static readonly Action? runQueuedFrame = Bind<Action>(typeof(EditorApplication), "UpdateSceneIfNeeded");
        static readonly Action? endFrame = Bind<Action>(typeof(Awaitable), "OnEndOfFrame");
        static readonly Action? runContinuations = Bind<Action>(SynchronizationContext.Current?.GetType(), "ExecuteTasks");
        static readonly Func<bool>? hasContinuations = Bind<Func<bool>>(SynchronizationContext.Current?.GetType(), "HasPendingTasks", SynchronizationContext.Current);
        static readonly Func<int> countFrameWaits = FindFrameWaits("_nextFrameAwaitables");
        static readonly Func<int> countFrameEndWaits = FindFrameWaits("_endOfFrameAwaitables");
        // an assembly surrounds the names of its references with null characters
        static readonly (byte[] Name, SnippetApis Api)[] apiNames =
        {
            (Encoding.UTF8.GetBytes("WaitForSecondsAsync"), SnippetApis.Frames),
            (Encoding.UTF8.GetBytes("AsyncOperation"), SnippetApis.Frames),
            (Encoding.UTF8.GetBytes("\0EndOfFrameAsync\0"), endFrame == null ? SnippetApis.PlayModeWait : SnippetApis.None),
            (Encoding.UTF8.GetBytes("\0FixedUpdateAsync\0"), SnippetApis.PlayModeWait),
            (Encoding.UTF8.GetBytes("\0get_isPlaying\0"), SnippetApis.PlayModeCheck),
            (Encoding.UTF8.GetBytes("delayCall"), SnippetApis.DelayedCalls),
            (Encoding.UTF8.GetBytes("DisplayProgressBar"), SnippetApis.ProgressBar),
            (Encoding.UTF8.GetBytes("DisplayCancelableProgressBar"), SnippetApis.ProgressBar),
        };

        static bool subscribed;
        static double fastSeconds;
        static double lastContinuation;
        static double lastFrame;
        static double lastTick;
        static int lastFrameCount;
        static bool ticked;

        /// <summary>Finds the APIs that need help among the names that a snippet's assembly refers to.</summary>
        internal static SnippetApis FindApis(byte[] assembly)
        {
            var apis = SnippetApis.None;
            foreach (var (name, api) in apiNames)
                if (assembly.AsSpan().IndexOf(name) >= 0)
                    apis |= api;
            return apis;
        }

        internal static bool AnyUses(SnippetApis apis)
            => snippets.Any(snippet => (snippet.Apis & apis) != 0 && !snippet.Execution.IsCompleted);

        internal static void Add(Task execution, SnippetApis apis, CancellationToken ct)
        {
            if (!subscribed)
                Subscribe();
            snippets.Add((execution, apis, ct));
            fastSeconds = FastSecondsPerSnippet;
            lastContinuation = lastTick = EditorApplication.timeSinceStartup;
            ticked = true;
            tick?.Invoke();
        }

        static void Subscribe()
        {
            subscribed = true;
            // after a pause, Unity runs continuations between tick and update. update would never notice them.
            var field = typeof(EditorApplication).GetField("tick", AnyVisibility);
            if (field?.FieldType == typeof(EditorApplication.CallbackFunction))
                field.SetValue(null, (EditorApplication.CallbackFunction?)field.GetValue(null) + OnTick);
            else
                EditorPump.Update += OnTick;
        }

        static void OnTick()
        {
            snippets.RemoveAll(static snippet => snippet.Execution.IsCompleted || snippet.Cancellation.IsCancellationRequested);
            if (snippets.Count == 0 || EditorApplication.isPlayingOrWillChangePlaymode)
                return;

            if (EditorApplication.delayCall != null && AnyUses(SnippetApis.DelayedCalls))
                Run(runDelayedCalls);

            var now = EditorApplication.timeSinceStartup;
            if (ticked)
                fastSeconds -= now - lastTick;
            lastTick = now;

            // Unity reports the end of a frame only in Play Mode
            if (Time.frameCount != lastFrameCount && countFrameEndWaits() > 0)
                Run(endFrame);
            lastFrameCount = Time.frameCount;

            // frames also run [ExecuteAlways] scripts, so only snippets that wait for frames get them
            bool waitsForFrame = countFrameWaits() + countFrameEndWaits() > 0;
            if (waitsForFrame || now - lastFrame >= SecondsBetweenFrames && AnyUses(SnippetApis.Frames))
            {
                lastFrame = now;
                EditorApplication.QueuePlayerLoopUpdate();
                Run(runQueuedFrame); // an Editor in the background can ignore the request
            }

            if (waitsForFrame)
                lastContinuation = now;
            if (hasContinuations?.Invoke() == true)
            {
                lastContinuation = now;
                Run(runContinuations);
            }

            ticked = fastSeconds > 0 && now - lastContinuation < SecondsBetweenContinuations;
            if (ticked)
                tick?.Invoke();
        }

        static void Run(Action? callbacks)
        {
            try
            {
                callbacks?.Invoke();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        static Func<int> FindFrameWaits(string fieldName)
        {
            var list = typeof(Awaitable).GetField(fieldName, AnyVisibility)?.GetValue(null);
            // Unity swaps two lists each frame
            var current = list?.GetType().GetField("_awaitables", AnyVisibility);
            return () => (current?.GetValue(list) as ICollection)?.Count ?? 0;
        }

        static TDelegate? Bind<TDelegate>(Type? type, string methodName, object? target = null) where TDelegate : Delegate
            => type?.GetMethod(methodName, AnyVisibility, null, Type.EmptyTypes, null)
                ?.CreateDelegate(typeof(TDelegate), target) as TDelegate;
    }

    [Flags]
    enum SnippetApis
    {
        None = 0,
        Frames = 1,
        DelayedCalls = 2,
        ProgressBar = 4,

        /// <summary>Awaits that Unity never completes in Edit Mode.</summary>
        PlayModeWait = 8,

        /// <summary>The snippet handles both modes itself.</summary>
        PlayModeCheck = 16,
    }
}
