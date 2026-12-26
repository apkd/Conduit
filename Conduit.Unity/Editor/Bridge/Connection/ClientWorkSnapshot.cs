#nullable enable

using System;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    sealed class ClientWorkSnapshot
    {
        internal static readonly ClientWorkSnapshot Empty = new(new(), 0);
        readonly int firstClient = -1;
        readonly int[]? otherClients;
        readonly bool hasDisconnectedWork;
        readonly long pendingResultExpiry;

        internal ClientWorkSnapshot(EditorCommandSchedule schedule, long pendingResultExpiry)
        {
            this.pendingResultExpiry = pendingResultExpiry;
            ActiveCommandType = schedule.ActiveCommandType;
            RunningCommands = schedule.DescribeRunning();
            var operations = schedule.Operations;
            if (operations.Count == 0)
                return;

            firstClient = operations[0].ClientID;
            hasDisconnectedWork = firstClient == 0;
            if (operations.Count == 1)
                return;

            otherClients = new int[operations.Count - 1];
            for (var index = 1; index < operations.Count; index++)
            {
                var clientId = operations[index].ClientID;
                otherClients[index - 1] = clientId;
                hasDisconnectedWork |= clientId == 0;
            }
        }

        internal string? ActiveCommandType { get; }
        internal string RunningCommands { get; }
        internal bool HasOutstandingWork => firstClient >= 0 || HasReconnectableWorkForAnyClient();

        internal bool HasOutstandingClientWork(int clientId)
            => clientId > 0 && (firstClient == clientId || otherClients != null && Array.IndexOf(otherClients, clientId) >= 0);

        internal bool HasReconnectableWorkForAnyClient()
            => hasDisconnectedWork || pendingResultExpiry != 0 && DateTime.UtcNow.Ticks < pendingResultExpiry;
    }
}
