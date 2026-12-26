#nullable enable

using System;
using System.Diagnostics;
using System.Threading;

namespace Conduit
{
    /// <summary>
    /// Stops a cancelled snippet that does not return from Unity's main thread, for example because of an endless loop.
    /// The execution context follows a snippet through its awaits, so it shows when code of the snippet runs on the thread.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    sealed class SnippetWatchdog
    {
        static readonly TimeSpan grace = TimeSpan.FromSeconds(2);
        static readonly TimeSpan pollInterval = TimeSpan.FromMilliseconds(250);
        static readonly AsyncLocal<SnippetWatchdog?> context = new(OnContextChanged);
        // Only the main thread needs watching. A pending delay per suspended snippet would keep
        // abandoned snippets and their entire Unity 7 script load context alive across reloads.
        static readonly Timer poll = new(static _ => Volatile.Read(ref running)?.Check());
        static SnippetWatchdog? running;

        readonly Thread thread = Thread.CurrentThread;
        readonly ThreadAborter aborter = new();
        readonly CancellationToken cancellation;
        long cancelledSince;
        volatile bool finished;

        SnippetWatchdog(CancellationToken cancellation) => this.cancellation = cancellation;

        /// <summary>Whether code of a snippet currently runs on the main thread. Safe to read from any thread.</summary>
        internal static bool IsSnippetRunning => Volatile.Read(ref running) != null;

        /// <summary>
        /// Watches the calling async method and everything it awaits, until <see cref="Finish"/>.
        /// The caller needs a try block that calls it at the end and in its catch block, because the exception can arrive anywhere.
        /// </summary>
        internal static SnippetWatchdog Start(CancellationToken ct)
        {
            var watchdog = new SnippetWatchdog(ct);
            context.Value = watchdog;
            return watchdog;
        }

        /// <summary>Ends the watch. The thread can continue normally, even after it was stopped.</summary>
        internal void Finish()
        {
            finished = true;
            Leave();
        }

        void Check()
        {
            if (!cancellation.IsCancellationRequested)
                return;

            var now = Stopwatch.GetTimestamp();
            var since = Interlocked.CompareExchange(ref cancelledSince, now, 0);
            if (since != 0 && (now - since) / (double)Stopwatch.Frequency >= grace.TotalSeconds)
                aborter.Send();
        }

        static void OnContextChanged(AsyncLocalValueChangedArgs<SnippetWatchdog?> change)
        {
            if (change.PreviousValue is { } previous && previous.thread == Thread.CurrentThread)
                previous.Leave();
            if (change.CurrentValue is { finished: false } current && current.thread == Thread.CurrentThread)
                current.Enter();
        }

        void Enter()
        {
            Interlocked.Exchange(ref cancelledSince, 0);
            aborter.Allow(resume: true);
            Volatile.Write(ref running, this);
            poll.Change(pollInterval, pollInterval);
        }

        void Leave()
        {
            aborter.Disallow();
            Volatile.Write(ref running, null);
            poll.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }
}
