#nullable enable

using System;
using System.Diagnostics;

namespace Conduit
{
    // append-only positions on the wire. A negative duration means the stage was not observed.
    enum BridgePhase
    {
        Pickup, Queue, Load, Invoke, Await, Refresh, Compilation, Reload, Settlement, Execution
    }

    [Serializable]
    sealed class BridgeTimings
    {
        public double[] milliseconds = new double[(int)BridgePhase.Execution + 1];
        public long started;
        public long execution;
        public long compilation;
        public long reload;

        internal BridgeTimings()
        {
            Array.Fill(milliseconds, -1d);
            started = Stopwatch.GetTimestamp();
        }

        internal void Split(BridgePhase phase)
        {
            Record(phase, started);
            started = Stopwatch.GetTimestamp();
        }

        internal void BeginExecution()
        {
            Split(BridgePhase.Queue);
            execution = started;
        }

        internal void Record(BridgePhase phase, long since)
        {
            if (since == 0)
                return;
            ref var elapsed = ref milliseconds[(int)phase];
            elapsed = Math.Max(0, elapsed) + (Stopwatch.GetTimestamp() - since) * 1000d / Stopwatch.Frequency;
        }

        internal double[] Finish()
        {
            Record(BridgePhase.Execution, execution);
            return milliseconds;
        }
    }
}
