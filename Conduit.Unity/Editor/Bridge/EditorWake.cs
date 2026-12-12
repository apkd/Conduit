#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using UnityEditor;

namespace Conduit
{
    static class EditorWake
    {
        static readonly Action? signalTick = FindSignalTick();
        static int signalled;
        static int remainingUpdates;
        static double deadline;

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

        internal static void OnEditorUpdate()
        {
            Volatile.Write(ref signalled, 0);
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
