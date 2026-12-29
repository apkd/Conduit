#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class EditorWake
    {
        internal static readonly Action? signalTick = FindSignalTick();
        static readonly Action? runDelayedCalls = typeof(EditorApplication)
            .GetMethod("Internal_CallDelayFunctions", BindingFlags.Static | BindingFlags.NonPublic, null, Type.EmptyTypes, null)
            ?.CreateDelegate(typeof(Action)) as Action;
        static int signalled;
        static long lastUpdate = System.Diagnostics.Stopwatch.GetTimestamp();
        static TaskCompletionSource<bool>? nextUpdate;

        /// <summary>How long Unity's main thread has been running something else. Safe to read from any thread.</summary>
        internal static double SecondsSinceUpdate
            => (System.Diagnostics.Stopwatch.GetTimestamp() - Volatile.Read(ref lastUpdate)) / (double)System.Diagnostics.Stopwatch.Frequency;

        static Action? FindSignalTick()
        {
            // only call the internal binding from workers on versions that mark it thread-safe
            var method = typeof(EditorApplication).GetMethod("SignalTick",
                BindingFlags.Static | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return method?.ReturnType == typeof(void) && method.GetCustomAttributes(inherit: false)
                .Any(attribute => attribute.GetType().GetProperty("IsThreadSafe")?.GetValue(attribute) is true)
                ? (Action)method.CreateDelegate(typeof(Action))
                : null;
        }

        internal static void Signal()
        {
            if (Interlocked.Exchange(ref signalled, 1) == 0)
                signalTick?.Invoke();
        }

        /// <summary>Runs the handlers in <see cref="EditorApplication.delayCall"/>. An idle Editor can leave them waiting for good.</summary>
        internal static void RunDelayedCalls()
        {
            try
            {
                runDelayedCalls?.Invoke();
            }
            catch (Exception exception)
            {
                UnityEngine.Debug.LogException(exception);
            }
        }

        /// <summary>Waits for the next update. An idle Editor runs it right away.</summary>
        internal static Task NextUpdateAsync()
        {
            Signal();
            // share the permanent update pump instead of modifying Unity's delegate field for each repaint
            return (nextUpdate ??= new()).Task;
        }

        internal static void OnEditorUpdate()
        {
            Volatile.Write(ref signalled, 0);
            Volatile.Write(ref lastUpdate, System.Diagnostics.Stopwatch.GetTimestamp());
            // the waiting code continues here, and can already wait for the update after this one
            var waiting = nextUpdate;
            nextUpdate = null;
            waiting?.SetResult(true);
        }
    }
}
