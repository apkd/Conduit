#nullable enable

using System;
using System.Collections.Generic;

namespace Conduit
{
    // a successful write isn't a receipt. reconnecting clients can still need a recent result.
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

        internal void ReleaseExclusive()
        {
            // protocol 10 clients can repeat these commands by ID after a lost response;
            // a retained test outcome keeps that repeat from starting a second run.
            if (exclusive is { CommandType: BridgeCommandTypes.PlayMode or BridgeCommandTypes.EditMode or BridgeCommandTypes.DiscardScenes
                or BridgeCommandTypes.RefreshAssetDatabase or BridgeCommandTypes.ReimportAssets
                or BridgeCommandTypes.RunTestsEditMode or BridgeCommandTypes.RunTestsPlayMode or BridgeCommandTypes.RunTestsPlayer } entry)
                AddRecent(entry);
            exclusive = null;
        }

        internal void Add(PersistedPendingResultState entry)
        {
            var kind = BridgeCommandKinds.Parse(entry.CommandType);
            if (kind == BridgeCommandKind.ExecuteCode || kind == BridgeCommandKind.DiscardScenes && entry.Result.outcome == ToolOutcome.Cancelled)
                AddRecent(entry);
            else if (!BridgeCommandKinds.CanRunAlongsideSnippets(kind))
            {
                ReleaseExclusive();
                exclusive = entry;
            }
        }

        void AddRecent(PersistedPendingResultState entry)
        {
            var now = DateTime.UtcNow.Ticks;
            var bytes = RetainedBytes(entry.Result);
            if (bytes > MaxBytes)
            {
                if (entry.CommandType == BridgeCommandTypes.ExecuteCode)
                    return; // a snippet resume cannot execute missing work

                // remember the ID without retaining oversized logs or changing an in-flight response.
                entry = new()
                {
                    CommandType = entry.CommandType, RequestID = entry.RequestID, Delivered = true,
                    Result = new()
                    {
                        outcome = entry.Result.outcome,
                        diagnostic = $"Original request: {entry.Result.outcome}. The full response was too large to retain.",
                    },
                };
                bytes = RetainedBytes(entry.Result);
            }
            entry.ExpiresUtcTicks = now + lifetime;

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
            entry.Delivered = true;
            if (exclusive == entry)
                ReleaseExclusive();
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
