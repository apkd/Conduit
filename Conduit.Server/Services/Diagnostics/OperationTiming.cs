using System.Diagnostics;

namespace Conduit;

// A sample follows the work, not the number of callers polling or reattaching to it.
sealed class OperationTiming(TimingWriter writer, string tool) : IDisposable
{
    static readonly string[] unityPhases = Enum.GetNames<BridgePhase>()
        .Select(name => "unity_" + name.ToLowerInvariant()).ToArray();
    readonly Dictionary<string, double> milliseconds = new(StringComparer.Ordinal);
    readonly long start = Stopwatch.GetTimestamp();
    long firstError;

    string? requestId;
    internal string Category { get; set; } = "other";

    internal Phase Measure(string name) => new(this, name);

    internal void Dispatched(string requestId)
    {
        this.requestId = requestId;
        milliseconds["queue"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    // progress is delivered on the receive loop, not the command's execution thread
    internal void FirstError() => Interlocked.CompareExchange(ref firstError, Stopwatch.GetTimestamp(), 0);

    internal void IncludeUnity(double[]? phases)
    {
        if (phases == null)
            return;

        for (int i = 0; i < Math.Min(phases.Length, unityPhases.Length); i++)
            if (phases[i] >= 0 && double.IsFinite(phases[i]))
                milliseconds[unityPhases[i]] = phases[i];
    }

    public void Dispose()
    {
        long end = Stopwatch.GetTimestamp();
        if (Volatile.Read(ref firstError) is > 0 and var error)
        {
            milliseconds["first_error"] = Stopwatch.GetElapsedTime(start, error).TotalMilliseconds;
            milliseconds["error_to_settlement"] = Stopwatch.GetElapsedTime(error, end).TotalMilliseconds;
        }
        milliseconds["total"] = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
        writer.Record(requestId ?? BridgeIdentifiers.CreateRequestId(), tool, Category, milliseconds);
    }

    internal readonly struct Phase(OperationTiming owner, string name) : IDisposable
    {
        readonly long began = Stopwatch.GetTimestamp();

        public void Dispose() => owner.milliseconds[name] =
            owner.milliseconds.GetValueOrDefault(name) + Stopwatch.GetElapsedTime(began).TotalMilliseconds;
    }
}
