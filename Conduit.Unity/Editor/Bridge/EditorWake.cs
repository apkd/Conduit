#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace Conduit
{
    static class EditorWake
    {
        static readonly Action? signalTick = FindSignalTick();
        static int signalled;
        static int remainingUpdates;
        static double deadline;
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
            return method?.ReturnType == typeof(void) && method.GetCustomAttributesData()
                .Any(attribute => attribute.AttributeType.FullName == "UnityEngine.Bindings.ThreadSafeAttribute")
                ? (Action)method.CreateDelegate(typeof(Action))
                : null;
        }

        internal static void Signal()
        {
            if (Interlocked.Exchange(ref signalled, 1) == 0)
                signalTick?.Invoke();
        }

        internal static void SnippetSuspended()
        {
            // accelerate short chains of awaits without driving ExecuteAlways scripts during long waits
            remainingUpdates = 4;
            deadline = EditorApplication.timeSinceStartup + 0.05;
        }

        // share the permanent update pump instead of modifying Unity's delegate field for each repaint
        internal static Task NextUpdateAsync() =>
            (nextUpdate ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        internal static void OnEditorUpdate()
        {
            Volatile.Write(ref signalled, 0);
            Volatile.Write(ref lastUpdate, System.Diagnostics.Stopwatch.GetTimestamp());
            nextUpdate?.SetResult(true);
            nextUpdate = null;
            if (remainingUpdates == 0)
                return;
            if (ConduitToolRunner.GetActiveCommandType() != BridgeCommandTypes.ExecuteCode
                || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.timeSinceStartup >= deadline)
            {
                remainingUpdates = 0;
                return;
            }

            remainingUpdates--;
            EditorApplication.QueuePlayerLoopUpdate();
        }
    }
}
