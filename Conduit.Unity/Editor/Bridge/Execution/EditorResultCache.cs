#nullable enable

using System;
using System.Collections.Generic;

namespace Conduit
{
    // A successful write isn't a receipt. Snippet reconnects may replay a recent terminal
    // result, but never start the snippet again if its result has expired.
    [Serializable]
    sealed class EditorResultCache
    {
        const int Capacity = 32;
        const int MaxBytes = 4 * 1024 * 1024;
        static readonly long lifetime = TimeSpan.FromMinutes(2).Ticks;
        public List<PersistedPendingResultState> results = new();
        public PersistedPendingResultState? exclusive;

        internal long PendingResultExpiry
        {
            get
            {
                if (exclusive?.RequestID is { Length: > 0 })
                    return long.MaxValue;
                for (int i = results.Count - 1; i >= 0; i--)
                    if (!results[i].Delivered)
                        return results[i].ExpiresUtcTicks;
                return 0;
            }
        }

        internal PersistedPendingResultState? Find(string requestId)
            => exclusive?.RequestID == requestId ? exclusive :
                results.Find(entry => entry.RequestID == requestId && entry.ExpiresUtcTicks > DateTime.UtcNow.Ticks);

        internal void ForgetPreviousExclusive() => exclusive = null;

        internal void Add(PersistedPendingResultState entry)
        {
            if (entry.CommandType != BridgeCommandTypes.ExecuteCode)
            {
                // Exclusive side effects retain their last undelivered result without a size or time limit.
                if (!BridgeCommandKinds.CanRunAlongsideSnippets(BridgeCommandKinds.Parse(entry.CommandType)))
                    exclusive = entry;
                return;
            }
            var now = DateTime.UtcNow.Ticks;
            entry.ExpiresUtcTicks = now + lifetime;
            var bytes = RetainedBytes(entry.Result);
            if (bytes > MaxBytes)
                return;

            var index = results.Count;
            while (index > 0 && results.Count - index < Capacity - 1)
            {
                var previous = results[index - 1];
                if (previous.ExpiresUtcTicks <= now || (bytes += RetainedBytes(previous.Result)) > MaxBytes)
                    break;
                index--;
            }
            results.RemoveRange(0, index);
            results.Add(entry);
        }

        internal void MarkDelivered(PersistedPendingResultState entry)
        {
            if (entry.CommandType == BridgeCommandTypes.ExecuteCode)
                entry.Delivered = true;
            else if (exclusive == entry)
                exclusive = null;
        }

        static long RetainedBytes(BridgeCommandResult result)
        {
            long chars = result.logs.Length;
            chars += result.return_value?.Length ?? 0;
            chars += result.background_logs?.Length ?? 0;
            chars += result.diagnostic?.Length ?? 0;
            chars += result.display_name?.Length ?? 0;
            chars += result.exception?.message?.Length ?? 0;
            chars += result.exception?.stack_trace?.Length ?? 0;
            long bytes = chars * sizeof(char);
            foreach (var artifact in result.artifacts)
                bytes += artifact.Content?.LongLength ?? 0;
            return bytes;
        }
    }
}
