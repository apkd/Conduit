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
        EditorIdleOwnership ownership;
        double lastActivity;

        internal EditorIdleCloseState(EditorIdleOwnership ownership, double now, Func<double?>? readAgentIdleSeconds = null)
        {
            this.readAgentIdleSeconds = readAgentIdleSeconds;
            this.ownership = ownership;
            lastActivity = now;
        }

        internal EditorIdleOwnership Ownership => ownership;

        internal void RecordUserInteraction() => ownership = EditorIdleOwnership.User;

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
