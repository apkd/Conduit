#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace Conduit
{
    // Unity supplies no request ID. ExecutionContext carries snippet ownership across awaits.
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class BridgeLogs
    {
        static readonly object gate = new();
        static readonly AsyncLocal<Capture?> owner = new();
        static readonly List<Capture> exclusive = new();
        static int captureCount;
        static BackgroundLogSummary? background;
        static bool backgroundEnabled;
        static bool hooked;

        internal static void Configure(bool enabled)
        {
            lock (gate)
            {
                backgroundEnabled = enabled;
                if (!enabled)
                    background = null;
                UpdateSubscription();
            }
        }

        internal static IDisposable StartCapture(Action<string, string, LogType> record, bool scoped = false)
        {
            lock (gate)
            {
                var capture = new Capture(record, scoped, owner.Value);
                if (scoped)
                    owner.Value = capture;
                else
                    exclusive.Add(capture);
                captureCount++;
                UpdateSubscription();
                return capture;
            }
        }

        internal static string? TakeBackground()
        {
            BackgroundLogSummary? summary;
            lock (gate)
            {
                summary = background;
                background = null;
            }

            return summary?.Format(); // stack cleanup and rendering never block the log callback
        }

        static void UpdateSubscription()
        {
            var needed = backgroundEnabled || captureCount > 0;
            if (needed == hooked)
                return;

            if (needed)
                Application.logMessageReceivedThreaded += Record;
            else
                Application.logMessageReceivedThreaded -= Record;
            hooked = needed;
        }

        static void Record(string message, string stackTrace, LogType type)
        {
            lock (gate)
            {
                var capture = owner.Value ?? (exclusive.Count > 0 ? exclusive[^1] : null);
                if (capture?.Record is { } record)
                    record(message, stackTrace, type);
                else if (backgroundEnabled)
                    (background ??= new()).Record(message, stackTrace, type);
            }
        }

        sealed class Capture : IDisposable
        {
            readonly bool scoped;
            Capture? previous;
            internal Action<string, string, LogType>? Record { get; private set; }

            internal Capture(Action<string, string, LogType> record, bool scoped, Capture? previous)
            {
                Record = record;
                this.scoped = scoped;
                this.previous = previous;
            }

            public void Dispose()
            {
                lock (gate)
                {
                    if (Record == null)
                        return;
                    // Detached tasks may retain this scope, but never its target or a later capture.
                    Record = null;
                    if (scoped && owner.Value == this)
                        owner.Value = previous;
                    else if (!scoped)
                        exclusive.Remove(this);
                    previous = null;
                    captureCount--;
                    UpdateSubscription();
                }
            }
        }
    }
}
