using System.Text;

namespace Conduit;

/// <summary>Samples appended log lines during Editor startup.</summary>
sealed class EditorLogProgress
{
    internal string Path { get; }
    readonly TimeProvider clock;
    internal static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(3);
    static readonly TimeSpan minute = TimeSpan.FromMinutes(1);
    const long startupLogLength = 256 * 1024;
    readonly Queue<(DateTimeOffset When, long Lines)> samples = new();
    readonly Lock gate = new();
    DateTimeOffset lastActivity;
    long start;
    long offset;
    bool readable;

    internal EditorLogProgress(string path, TimeProvider clock, DateTimeOffset? editorStarted = null)
    {
        Path = path;
        this.clock = clock;
        var snapshot = UnityEditorLogProbe.GetEditorLogSnapshot(path);
        readable = snapshot.LastWriteUtc.HasValue;
        offset = snapshot.Length;
        start = editorStarted.HasValue ? 0 : offset; // the log of a known Editor belongs to it alone
        lastActivity = editorStarted is { } launch
            ? (snapshot.LastWriteUtc > launch ? snapshot.LastWriteUtc.Value : launch) : clock.GetUtcNow();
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
                    start = offset = 0;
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

    /// <summary>Reads the package error that stops Unity at startup, before it loads any code.</summary>
    internal string? ReadPackageError()
    {
        const int startupContinued = 40;
        lock (gate)
            return ReadBlock(Path, start, startupLogLength, startupContinued,
                    static line => line.Contains("An error occurred while resolving packages", StringComparison.Ordinal))
                ?.Split('\n') is { Length: < startupContinued } lines ? string.Join('\n', lines.Take(8)) : null;
    }

    /// <summary>Reads the first crash report logged since sampling began.</summary>
    internal string? ReadCrash()
    {
        lock (gate)
            return ReadBlock(Path, start, long.MaxValue, 11, IsCrash);
    }

    /// <summary>Whether Unity got past the Safe Mode prompt, which it shows for compile errors during startup.</summary>
    internal bool FinishedLoading()
    {
        lock (gate)
            return ReadBlock(Path, start, long.MaxValue, 1,
                static line => line.StartsWith("[Project] Loading completed", StringComparison.Ordinal)) != null;
    }

    /// <summary>Lists the scripts in which Unity replaced obsolete API calls.</summary>
    internal string[] ReadUpdatedScripts()
    {
        lock (gate)
            return Read(Path, start, long.MaxValue, static lines =>
            {
                var scripts = new HashSet<string>(StringComparer.Ordinal);
                var listed = false;
                foreach (var line in lines)
                    if (line.StartsWith("[API Updater] Updated Files:", StringComparison.Ordinal))
                        listed = true;
                    else if (line.StartsWith("Finished running ScriptUpdaters", StringComparison.Ordinal))
                        listed = false;
                    else if (listed && line.EndsWith(".cs", StringComparison.Ordinal))
                        scripts.Add(line);
                return scripts.ToArray();
            }) ?? [];
    }

    /// <summary>Reads the first crash report near the end of the log.</summary>
    internal static string? ReadRecentCrash(string? path) =>
        UnityEditorLogProbe.GetEditorLogSnapshot(path) is { Length: > 0 } log
            ? ReadBlock(path!, Math.Max(0, log.Length - (1 << 20)), long.MaxValue, 11, IsCrash) : null;

    static bool IsCrash(string line)
        => line.Contains("Caught fatal signal", StringComparison.Ordinal)
           || line.Contains("Crash!!!", StringComparison.Ordinal)
           || line.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase)
           // libc assertions abort the process. Unity's own "Assertion failed on expression" does not.
           || line.Contains("Assertion `", StringComparison.Ordinal)
           || line.Contains("Assertion '", StringComparison.Ordinal);

    static string? ReadBlock(string path, long start, long length, int lineCount, Func<string, bool> isFirstLine) =>
        Read(path, start, length, lines =>
            string.Join('\n', lines.SkipWhile(line => !isFirstLine(line)).Take(lineCount)).TrimEnd() is { Length: > 0 } block ? block : null);

    static T? Read<T>(string path, long start, long length, Func<IEnumerable<string>, T?> select) where T : class
    {
        try
        {
            using var stream = Open(path);
            stream.Position = start;
            using var reader = new StreamReader(stream);
            return select(Lines());

            IEnumerable<string> Lines()
            {
                while (stream.Position - start < length && reader.ReadLine() is { } line)
                    yield return ConduitText.RemoveControlCharacters(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string Report(string project, string diagnostic, string? logPath, bool includeTail = true)
        => AppendLog($"Project: {project}\nDiagnostic: {diagnostic}", logPath, includeTail);

    /// <summary>Reports a restart that made progress, which starts with the project.</summary>
    internal static string Report(StringBuilder progress, string diagnostic, string? logPath)
        => AppendLog($"{progress.ToTrimmedString()}\nDiagnostic: {diagnostic}", logPath, includeTail: true);

    static string AppendLog(string report, string? logPath, bool includeTail)
    {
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
            var lines = ConduitText.RemoveControlCharacters(Encoding.UTF8.GetString(tail[..read])).TrimEnd().Split('\n');
            if (lines[^1].Length > 0)
                report += "\n" + string.Join('\n', lines.TakeLast(8));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return report;
    }

    static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
