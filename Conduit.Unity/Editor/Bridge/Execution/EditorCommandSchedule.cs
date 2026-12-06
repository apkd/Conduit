#nullable enable

using System.Collections.Generic;

namespace Conduit
{
    // The running prefix can shrink out of order. Everything after it is FIFO.
    sealed class EditorCommandSchedule
    {
        readonly List<PendingOperationState> operations = new();
        int running;

        internal IReadOnlyList<PendingOperationState> Operations => operations;
        internal PendingOperationState? Exclusive
            => running > 0 && !BridgeCommandKinds.CanRunAlongsideSnippets(operations[0].Kind) ? operations[0] : null;
        internal string? ActiveCommandType => running > 0 ? operations[0].CommandType : null;

        internal void Enqueue(PendingOperationState operation) => operations.Add(operation);

        internal void RestoreExclusive(PendingOperationState operation)
        {
            operations.Insert(0, operation);
            running++;
        }

        internal PendingOperationState? Find(string requestId)
            => operations.Find(operation => operation.RequestID == requestId);

        internal PendingOperationState? StartNext()
        {
            if (running == operations.Count || Exclusive != null)
                return null;

            var next = operations[running];
            if (!next.IsAcknowledged || running > 0 && !BridgeCommandKinds.CanRunAlongsideSnippets(next.Kind))
                return null;

            running++;
            return next;
        }

        internal void Remove(PendingOperationState operation)
        {
            var index = operations.IndexOf(operation);
            operations.RemoveAt(index);
            if (index < running)
                running--;
        }
    }
}
