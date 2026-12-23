using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Conduit;

/// <summary>
/// Replies before the client gives up on a snippet, which continues to run.
/// The client then collects the result or stops the snippet with another snippet that contains only one of the two calls below.
/// </summary>
sealed partial class LongSnippets(TimeSpan replyAfter, TimeProvider clock)
{
    const int MaxRuns = 50;
    /// <summary>Snippets whose caller was told to collect the result.</summary>
    readonly ConcurrentDictionary<(string Target, string Name), Run> runs = [];

    [GeneratedRegex("""^\s*(?:return\s+)?(?:await\s+)?(?<call>Collect|Cancel)\s*\(\s*"(?<name>[^"]+)"\s*\)\s*;?\s*$""")]
    private static partial Regex FollowUpPattern { get; }

    /// <summary>Handles <c>Collect("12.cs");</c> and <c>Cancel("12.cs");</c>. Returns null for all other snippets.</summary>
    internal Task<ToolExecutionResult>? TryFollowUp(string target, string snippet, CancellationToken caller)
    {
        if (FollowUpPattern.Match(snippet) is not { Success: true } match)
            return null;

        var name = match.Groups["name"].Value;
        return FollowUpAsync(target, name, cancel: match.Groups["call"].Value == "Cancel", caller);
    }

    async Task<ToolExecutionResult> FollowUpAsync(string target, string name, bool cancel, CancellationToken caller)
    {
        if (runs.TryGetValue((target, name), out var run))
        {
            if (cancel)
                await run.Lifetime.CancelAsync();
            if (await WaitAsync(run, caller) is not { } result)
                return DescribeRunning(name, run);
            if (runs.TryRemove(new((target, name), run)))
                return result;
        }
        return new()
        {
            Outcome = ToolOutcome.Exception,
            Diagnostic = $"`{name}` is not running, and it has no result to collect. A result can be collected once.",
        };
    }

    /// <param name="getName">Returns null until Conduit has compiled the snippet and is ready to start it.</param>
    internal async Task<ToolExecutionResult> RunAsync(
        string target, Func<string?> getName, Func<CancellationToken, Task<ToolExecutionResult>> start, CancellationToken caller)
    {
        var lifetime = new CancellationTokenSource();
        // a caller that was told to collect the result later no longer owns the snippet
        using var cancellation = caller.Register(lifetime.Cancel);
        var run = new Run(start(lifetime.Token), lifetime, clock.GetTimestamp());
        if (await WaitAsync(run, CancellationToken.None) is { } result)
            return result;
        if (getName() is { } name)
            return DescribeRunning(Keep(target, name, run), run);

        await lifetime.CancelAsync();
        var duration = clock.GetElapsedTime(run.Started);
        return ToolExecutionResult.Timeout(duration, $"Unity did not start the snippet within {duration.TotalSeconds:0} seconds. Conduit cancelled it.");
    }

    /// <summary>Returns null if the snippet needs longer than the client waits.</summary>
    async Task<ToolExecutionResult?> WaitAsync(Run run, CancellationToken caller)
    {
        try
        {
            return await run.Work.WaitAsync(replyAfter, clock, caller);
        }
        catch (TimeoutException)
        {
            return run.Work.IsCompleted ? await run.Work : null;
        }
    }

    ToolExecutionResult DescribeRunning(string name, Run run) => new()
    {
        Outcome = ToolOutcome.Success,
        Diagnostic = $"""
            `{name}` is still running after {clock.GetElapsedTime(run.Started).TotalSeconds:0} seconds.
            To get its result, call `execute_code` with the snippet: Collect("{name}");
            To stop it, call `execute_code` with the snippet: Cancel("{name}");
            """,
    };

    /// <summary>Returns the name for the follow-up calls. The same snippet can run several times at once.</summary>
    string Keep(string target, string name, Run run)
    {
        var key = name;
        for (var number = 2; !runs.TryAdd((target, key), run); number++)
            key = $"{name}#{number}";

        var finished = runs.Where(pair => pair.Value.Work.IsCompleted && pair.Value != run);
        foreach (var uncollected in finished.OrderBy(pair => pair.Value.Started).Take(runs.Count - MaxRuns))
            runs.TryRemove(uncollected);
        return key;
    }

    sealed record Run(Task<ToolExecutionResult> Work, CancellationTokenSource Lifetime, long Started);
}
