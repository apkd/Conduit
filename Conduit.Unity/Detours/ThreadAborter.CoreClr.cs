#if ENABLE_CORECLR
#nullable enable

using System;
using System.Diagnostics;
using System.Threading;
using ThreadState = System.Threading.ThreadState;

namespace Conduit
{
    /// <summary>Lets other threads stop code that makes the current thread wait, with a ThreadInterruptedException.</summary>
    /// <remarks>
    /// It only stops loops of snippets, which call <see cref="SnippetLoop"/>.
    /// .NET 10 can raise a ThreadAbortException in other loops, but on Linux this often ends the process.
    /// The fixes are dotnet/runtime#136882 and dotnet/runtime#137263. Unity's own catch blocks would need special care too,
    /// because .NET raises that exception again at the end of each one.
    /// </remarks>
    sealed class ThreadAborter
    {
        /// <summary>Whether it stops loops in project scripts.</summary>
        internal static bool StopsLoops => false;

        // the finally blocks need this time to finish. afterwards, the code has probably caught the exception and continued.
        static readonly long pause = 5 * Stopwatch.Frequency;

        readonly Thread thread = Thread.CurrentThread;
        int allowed;
        int sending;
        int sent;
        long next;

        internal static bool IsAbort(Exception exception) => exception is ThreadInterruptedException;

        /// <summary>
        /// Raises the exception if the thread waits or runs a snippet loop, and allows it. Call it repeatedly until the thread responds.
        /// It does not disturb the cleanup code that runs in the first seconds after the exception arrived.
        /// </summary>
        internal void Send()
        {
            if (Interlocked.CompareExchange(ref sending, 1, 0) != 0)
                return;

            if (Volatile.Read(ref allowed) == 1)
            {
                SnippetLoop.Stopped = this;
                if ((thread.ThreadState & ThreadState.WaitSleepJoin) != 0 && TryTakeTurn())
                {
                    Volatile.Write(ref sent, 1);
                    thread.Interrupt();
                }
            }
            Volatile.Write(ref sending, 0);
        }

        /// <summary>Called by each snippet loop after <see cref="Send"/>. Returns whether the loop has to raise the exception.</summary>
        internal bool TryStopLoop() => thread == Thread.CurrentThread && TryTakeTurn();

        /// <summary>Lets either a wait or a loop raise the exception, but not both.</summary>
        bool TryTakeTurn()
        {
            var now = Stopwatch.GetTimestamp();
            var due = Interlocked.Read(ref next);
            return now >= due && Interlocked.CompareExchange(ref next, now + pause, due) == due;
        }

        internal void Allow(bool resume = false)
        {
            // An await in a snippet's finally block must not shorten its time for cleanup.
            if (!resume)
                Interlocked.Exchange(ref next, 0);
            Volatile.Write(ref allowed, 1);
        }

        /// <summary>
        /// Called by the thread itself. Afterwards, the exception does not arrive.
        /// Returns whether it was sent since <see cref="Allow"/>.
        /// </summary>
        internal bool Disallow()
        {
            Interlocked.Exchange(ref allowed, 0);
            while (Volatile.Read(ref sending) == 1)
                Thread.Yield();
            SnippetLoop.Stopped = null;
            if (Interlocked.Exchange(ref sent, 0) == 0)
                return false;

            try
            {
                Thread.Sleep(1); // if the wait ended before the interrupt, the next one throws
            }
            catch (ThreadInterruptedException) { }
            return true;
        }
    }
}
#endif
