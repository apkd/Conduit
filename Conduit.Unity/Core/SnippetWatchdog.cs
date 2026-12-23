#nullable enable

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit
{
    /// <summary>
    /// Stops a cancelled snippet that does not return from Unity's main thread, for example because of an endless loop.
    /// The execution context follows a snippet through its awaits, so it shows when code of the snippet runs on the thread.
    /// </summary>
    sealed class SnippetWatchdog
    {
        static readonly TimeSpan grace = TimeSpan.FromSeconds(2);
        static readonly TimeSpan pollInterval = TimeSpan.FromMilliseconds(250);
        static readonly AsyncLocal<SnippetWatchdog?> context = new(OnContextChanged);
        static SnippetWatchdog? running;

        readonly Thread thread = Thread.CurrentThread;
        readonly ThreadAborter aborter = new();
        long since;
        volatile bool finished;

        /// <summary>Whether code of a snippet currently runs on the main thread. Safe to read from any thread.</summary>
        internal static bool IsSnippetRunning => Volatile.Read(ref running) != null;

        /// <summary>
        /// Watches the calling async method and everything it awaits, until <see cref="Finish"/>.
        /// The caller needs a try block that calls it at the end and in its catch block, because the exception can arrive anywhere.
        /// </summary>
        internal static SnippetWatchdog Start(CancellationToken ct)
        {
            var watchdog = new SnippetWatchdog();
            context.Value = watchdog;
            _ = watchdog.WatchAsync(ct);
            return watchdog;
        }

        /// <summary>Ends the watch. The thread can continue normally, even after it was stopped.</summary>
        internal void Finish()
        {
            finished = true;
            Leave();
        }

        async Task WatchAsync(CancellationToken ct)
        {
            long cancelled = 0;
            while (true)
            {
                await Task.Delay(pollInterval).ConfigureAwait(false);
                if (finished)
                    return;
                if (!ct.IsCancellationRequested)
                    continue;

                var now = Stopwatch.GetTimestamp();
                if (cancelled == 0)
                    cancelled = now;
                if ((now - Math.Max(cancelled, Volatile.Read(ref since))) / (double)Stopwatch.Frequency >= grace.TotalSeconds)
                    aborter.Send();
            }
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
            Volatile.Write(ref since, Stopwatch.GetTimestamp());
            Volatile.Write(ref running, this);
            aborter.Allow();
        }

        void Leave()
        {
            aborter.Disallow();
            Volatile.Write(ref running, null);
        }
    }
}
