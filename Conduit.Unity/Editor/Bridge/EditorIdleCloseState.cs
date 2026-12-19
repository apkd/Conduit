#nullable enable

using System;

namespace Conduit
{
    enum EditorIdleOwnership { User, Agent }
    enum EditorIdleAvailability { Busy, Idle }

    // input ownership survives reloads; elapsed idle time starts fresh after a reload
    sealed class EditorIdleCloseState
    {
        readonly Func<double?>? readAgentIdleSeconds;
        double lastActivity;
        double lastUserInput;
        EditorIdleOwnership ownership;

        internal EditorIdleCloseState(
            EditorIdleOwnership ownership,
            double now,
            Func<double?>? readAgentIdleSeconds = null,
            double lastUserInput = double.NegativeInfinity
        )
        {
            this.readAgentIdleSeconds = readAgentIdleSeconds;
            this.ownership = ownership;
            lastActivity = now;
            this.lastUserInput = lastUserInput;
        }

        internal EditorIdleOwnership Ownership => ownership;
        internal double LastUserInput => lastUserInput;

        internal void RecordUserInteraction(double now)
        {
            ownership = EditorIdleOwnership.User;
            lastUserInput = now;
        }

        // commands take ownership immediately for idle closing, but must not slow down a user mid-interaction
        internal bool UseAgentThrottle(double now, int graceSeconds)
            => ownership == EditorIdleOwnership.Agent && now - lastUserInput >= graceSeconds;

        internal void RecordAgentInteraction(double now)
        {
            ownership = EditorIdleOwnership.Agent;
            Postpone(now);
        }

        internal void Postpone(double now) => lastActivity = now;

        internal bool ShouldClose(double now, double minutes, EditorIdleAvailability availability)
        {
            if (availability == EditorIdleAvailability.Busy || ownership == EditorIdleOwnership.User)
            {
                Postpone(now);
                return false;
            }

            var timeout = minutes * 60d;
            if (!(timeout > 0 && now - lastActivity >= timeout))
                return false;

            // only consult the hook at expiry. Credit the time of the activity, not the time we noticed it.
            if (readAgentIdleSeconds?.Invoke() is not double age || age < 0 || age >= timeout)
                return true;

            Postpone(now - age);
            return false;
        }
    }
}
