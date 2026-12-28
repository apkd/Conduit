using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Conduit;

readonly record struct RestartTarget(UnityEditorProcessRuntimeInfo Editor, EditorLogSnapshot? StalledLog = null, bool Unresponsive = false)
{
    /// <summary>
    /// Whether the accepted warning also covers the Editor as it is now. The one about an Editor that does not answer
    /// is stricter, so it still counts when a slow Editor answers the repeated call in time.
    /// </summary>
    internal bool Covers(UnityEditorProcessRuntimeInfo editor, bool responsive)
        => StalledLog == null && Editor == editor && (Unresponsive || responsive);
}
readonly record struct RestartCaller(string? ThreadId, string? SessionId);

sealed class RestartPrompt(RestartTarget target)
{
    readonly HashSet<OperationKey> recipients = [];
    internal RestartTarget Target { get; } = target;
    internal bool TryDeliver(OperationKey key) => recipients.Add(key);
}

// Only a delivered prompt authorizes a subsequent call. A detached operation can finish long before collection.
sealed class RestartConfirmations(TimeProvider clock)
{
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(20);
    readonly Lock gate = new();
    readonly Dictionary<OperationKey, (RestartTarget Target, long Shown)> pending = [];

    internal static OperationKey Key(string project, IReadOnlyList<string>? arguments,
        IReadOnlyDictionary<string, string?>? environment, RestartCaller caller)
    {
        var callerAndArgs = JsonSerializer.Serialize(
            [caller.ThreadId ?? "", caller.SessionId ?? "", .. arguments ?? []],
            ConduitJsonContext.Default.StringArray);
        var variables = environment?.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value == null ? pair.Key : $"{pair.Key}={pair.Value}").ToArray();
        var input = callerAndArgs + JsonSerializer.Serialize(variables ?? [], ConduitJsonContext.Default.StringArray);
        return new(project, BridgeCommandTypes.Restart, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))));
    }

    internal async Task<ToolExecutionResult> RunAsync(OperationKey key, CancellationToken caller,
        Func<RestartTarget?, Task<ToolExecutionResult>> execute)
    {
        caller.ThrowIfCancellationRequested();
        RestartTarget? confirmed = null;
        lock (gate)
        {
            foreach (var pair in pending)
                if (clock.GetElapsedTime(pair.Value.Shown) >= Window)
                    pending.Remove(pair.Key);
            if (pending.Remove(key, out var previous))
                confirmed = previous.Target;
        }

        var result = await execute(confirmed);
        // A shared result may reach different callers. A late waiter must not rearm the same prompt.
        if (result.RestartPrompt is { } prompt && !caller.IsCancellationRequested)
            lock (gate)
                if (prompt.TryDeliver(key))
                    pending[key] = (prompt.Target, clock.GetTimestamp());
        return result;
    }
}
