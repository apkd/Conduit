using System.Text;

namespace Conduit;

/// <summary>Samples appended log lines during Editor startup.</summary>
sealed class EditorLogProgress
{
    internal string Path { get; }
    readonly TimeProvider clock;
    internal static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(3);
    static readonly TimeSpan minute = TimeSpan.FromMinutes(1);
    readonly Queue<(DateTimeOffset When, long Lines)> samples = new();
    readonly Lock gate = new();
    DateTimeOffset lastActivity;
    long offset;
    bool readable;

    internal EditorLogProgress(string path, TimeProvider clock, DateTimeOffset? editorStarted = null)
    {
        Path = path;
        this.clock = clock;
        var snapshot = UnityEditorLogProbe.GetEditorLogSnapshot(path);
        readable = snapshot.LastWriteUtc.HasValue;
        offset = snapshot.Length;
        lastActivity = editorStarted is { } start
            ? (snapshot.LastWriteUtc > start ? snapshot.LastWriteUtc.Value : start) : clock.GetUtcNow();
    }

    internal bool IsQuiet
    {
        get { lock (gate) return clock.GetUtcNow() - lastActivity >= QuietPeriod; }
    }

    internal string QuietReason
    {
        get { lock (gate) return readable ? "No Editor log activity for 3 minutes." : "No observable progress for 3 minutes; the Editor log is unavailable."; }
    }

    internal void Sample()
    {
        lock (gate)
        {
            try
            {
                using var stream = Open(Path);
                readable = true;
                long end = stream.Length;
                if (end < offset)
                    offset = 0;
                if (offset == end)
                    return;
                stream.Position = offset;
                Span<byte> buffer = stackalloc byte[8192];
                long lines = 0;
                while (stream.Position < end)
                {
                    int count = stream.Read(buffer[..(int)Math.Min(end - stream.Position, buffer.Length)]);
                    if (count == 0)
                        break;
                    lines += buffer[..count].Count((byte)'\n');
                }
                offset = stream.Position;
                lastActivity = clock.GetUtcNow();
                Trim(lastActivity);
                samples.Enqueue((lastActivity, lines));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { readable = false; }
        }
    }

    internal string Describe()
    {
        lock (gate)
        {
            if (!readable)
                return "Restarting (Editor log unavailable)";
            var now = clock.GetUtcNow();
            Trim(now);
            long recent = 0, total = 0;
            foreach (var (when, lines) in samples)
            {
                if (now - when < minute)
                    recent += lines;
                total += lines;
            }
            var count = recent != 0 ? recent : total;
            return $"Restarting (logged {count} {(count == 1 ? "line" : "lines")} in the last {(recent != 0 ? "minute" : "3 minutes")})";
        }
    }

    void Trim(DateTimeOffset now)
    {
        while (samples.TryPeek(out var first) && now - first.When >= QuietPeriod)
            samples.Dequeue();
    }

    internal static string Report(string project, string diagnostic, string? logPath, bool includeTail = true)
    {
        var report = $"Project: {project}\nDiagnostic: {diagnostic}";
        if (string.IsNullOrEmpty(logPath))
            return report;
        report += $"\nEditor log: {logPath}";
        if (!includeTail)
            return report;
        try
        {
            using var stream = Open(logPath);
            var size = (int)Math.Min(stream.Length, 4096);
            stream.Seek(-size, SeekOrigin.End);
            Span<byte> tail = stackalloc byte[size];
            var read = stream.ReadAtLeast(tail, size, throwOnEndOfStream: false);
            var lines = Encoding.UTF8.GetString(tail[..read]).TrimEnd().Split('\n');
            if (lines[^1].Length > 0)
                report += "\n" + string.Join('\n', lines.TakeLast(8));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return report;
    }

    static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
