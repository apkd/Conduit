#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using UnityEditor;

namespace Conduit
{
    /// <summary>
    /// Drives all recurring Conduit work from one Editor update handler.
    /// Unity stops at the first handler that throws, so this one stays ahead of the others.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class EditorPump
    {
        static readonly List<Action> handlers = new();
        static readonly HashSet<string> reportedErrors = new();
        static Action[] snapshot = Array.Empty<Action>();
        static EditorApplication.CallbackFunction? knownHandlers;
        static SynchronizationContext? mainThread;
        static volatile int runs;

        internal static event Action Update
        {
            add
            {
                handlers.Add(value);
                snapshot = handlers.ToArray();
                if (mainThread != null)
                    return;
                mainThread = SynchronizationContext.Current;
                MoveToFront();
            }
            remove
            {
                handlers.Remove(value);
                snapshot = handlers.ToArray();
            }
        }

        /// <summary>
        /// Runs the pump although a throwing handler ahead of it keeps Unity from reaching it.
        /// Can be called from any thread. When a blocked main thread is free again, it runs the pump once for all calls
        /// and only if Unity has not, because handlers count updates.
        /// </summary>
        internal static void Rescue()
        {
            var previousRuns = runs;
            mainThread?.Post(_ =>
            {
                if (runs == previousRuns)
                    Run();
            }, null);
        }

        static void Run()
        {
            runs++;
            if (!ReferenceEquals(EditorApplication.update, knownHandlers))
                MoveToFront();

            foreach (var handler in snapshot)
                try
                {
                    handler();
                }
                catch (Exception exception)
                {
                    if (reportedErrors.Add(exception.GetType() + exception.Message))
                        ConduitDiagnostics.Error("A Conduit update handler failed.", exception);
                }
        }

        static void MoveToFront()
        {
            EditorApplication.CallbackFunction run = Run;
            if (EditorApplication.update?.GetInvocationList()[0] is not EditorApplication.CallbackFunction first || first != run)
            {
                EditorApplication.update -= run;
                EditorApplication.update = run + EditorApplication.update;
            }
            knownHandlers = EditorApplication.update;
        }
    }
}
