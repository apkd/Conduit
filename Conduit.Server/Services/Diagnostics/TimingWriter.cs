using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace Conduit;

sealed class TimingWriter : IDisposable
{
    const string Prefix = "conduit-timings-";
    const int Capacity = 1024;
    const int FileLimit = 4 * 1024 * 1024;
    static readonly JsonSerializerOptions json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    readonly Channel<Sample> queue = Channel.CreateBounded<Sample>(new BoundedChannelOptions(Capacity)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    readonly CancellationTokenSource stopping = new();
    readonly Task worker;

    internal TimingWriter(string directory) => worker = RunAsync(directory);

    internal void Record(
        string requestId,
        string tool,
        string category,
        IReadOnlyDictionary<string, double> milliseconds
    ) => queue.Writer.TryWrite(new(DateTimeOffset.UtcNow, requestId, tool, category, milliseconds));

    public void Dispose()
    {
        if (!queue.Writer.TryComplete())
            return;

        stopping.Cancel();
        worker.GetAwaiter().GetResult();
        stopping.Dispose();
    }

    async Task RunAsync(string directory)
    {
        var recent = new Queue<Sample>();
        var batch = new List<Sample>();
        while (await queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stopping.Token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            batch.Clear();
            while (batch.Count < Capacity && queue.Reader.TryRead(out var sample))
                batch.Add(sample);

            try
            {
                Directory.CreateDirectory(directory);
                var stem = Path.Combine(directory, Prefix + Environment.ProcessId);
                var firstBatch = recent.Count == 0;
                Append(stem + ".jsonl", batch);
                foreach (var sample in batch)
                {
                    if (recent.Count == Capacity)
                        recent.Dequeue();
                    recent.Enqueue(sample);
                }
                WriteSummary(stem, recent);
                if (firstBatch)
                    Prune(directory);
            }
            catch (Exception)
            {
                // Diagnostics are best effort. A later batch can retry after an I/O failure.
            }
        }
    }

    static void Append(string path, List<Sample> batch)
    {
        FileStream Open() => File.Open(path, FileMode.Append, FileAccess.Write, FileShare.Read);

        var stream = Open();
        try
        {
            foreach (var sample in batch)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(sample, json);
                if (bytes.Length >= FileLimit)
                    continue;

                if (stream.Position + bytes.Length + 1 > FileLimit)
                {
                    stream.Dispose();
                    File.Move(path, path + ".1", overwrite: true);
                    stream = Open();
                }
                stream.Write(bytes);
                stream.WriteByte((byte)'\n');
            }
        }
        finally
        {
            stream.Dispose();
        }
    }

    static void WriteSummary(string stem, Queue<Sample> recent)
    {
        var phases = recent
            .SelectMany(sample => sample.Milliseconds, (sample, phase) =>
                (sample.Tool, sample.Category, Phase: phase.Key, phase.Value))
            .GroupBy(value => (value.Tool, value.Category, value.Phase))
            .Select(group =>
            {
                var times = group.Select(value => value.Value).Order().ToArray();
                double Percentile(int p) => times[(times.Length * p - 1) / 100];
                return new
                {
                    group.Key.Tool,
                    group.Key.Category,
                    group.Key.Phase,
                    Count = times.Length,
                    P50Ms = Percentile(50),
                    P95Ms = Percentile(95),
                    P99Ms = Percentile(99),
                };
            });
        var summary = JsonSerializer.SerializeToUtf8Bytes(new { Requests = recent.Count, Phases = phases }, json);
        File.WriteAllBytes(stem + ".summary.tmp", summary);
        File.Move(stem + ".summary.tmp", stem + ".summary.json", overwrite: true);
    }

    static void Prune(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, Prefix + "*.jsonl")
                     .OrderByDescending(File.GetLastWriteTimeUtc)
                     .Skip(8))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!int.TryParse(name.AsSpan(Prefix.Length), out var pid) || pid <= 0 || name != Prefix + pid)
                continue;

            try
            {
                using var process = Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                File.Delete(path);
                File.Delete(path + ".1");
                var stem = Path.Combine(directory, name);
                File.Delete(stem + ".summary.json");
                File.Delete(stem + ".summary.tmp");
            }
        }
    }

    readonly record struct Sample(
        DateTimeOffset Timestamp,
        string RequestId,
        string Tool,
        string Category,
        IReadOnlyDictionary<string, double> Milliseconds);
}
