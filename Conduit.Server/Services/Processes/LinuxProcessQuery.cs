#if CONDUIT_LINUX
using System.Text;

namespace Conduit;

static partial class LinuxProcessQuery
{
    internal static bool TryQueryProcessesByName(string processName, out UnityProjectProcessInfo[] processes)
    {
        processes = [];
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(processName) || !Directory.Exists("/proc"))
            return false;

        try
        {
            var results = new List<UnityProjectProcessInfo>();
            foreach (var (directoryPath, processId) in Processes())
            {
                if (TryReadProcessInfo(directoryPath, processId, processName, out var processInfo))
                    results.Add(processInfo);
            }

            processes = results.Count == 0 ? [] : results.ToArray();
            return true;
        }
        catch
        {
            return false;
        }
    }

    static IEnumerable<(string Directory, int Id)> Processes()
    {
        foreach (var path in Directory.EnumerateDirectories("/proc"))
            if (int.TryParse(Path.GetFileName(path.AsSpan()), out var pid))
                yield return (path, pid);
    }

    static bool TryReadProcessInfo(string directoryPath, int processId, string processName, out UnityProjectProcessInfo processInfo)
    {
        processInfo = default;
        var executablePath = TryReadExecutablePath(directoryPath);
        var comm = TryReadComm(directoryPath);
        bool matches = MatchesProcessName(processName, comm, executablePath);
        // Unity renames its main thread; across a namespace boundary /proc/pid/exe can also be unreadable
        if (!matches && comm?.StartsWith(processName, StringComparison.OrdinalIgnoreCase) != true)
            return false;

        if (ReadStat(directoryPath) is { Exited: true } or { Forked: true } || IsCoreDumping(directoryPath))
            return false;

        var commandLine = TryReadCommandLine(directoryPath, out var argv0);
        if (!matches && !MatchesProcessName(processName, null, argv0))
            return false;
        processInfo = new(processId, executablePath ?? (Path.IsPathRooted(argv0) ? argv0 : null), commandLine);
        return true;
    }

    readonly record struct ProcessStat(ulong Start, bool Forked, bool Exited);

    static ProcessStat? ParseStat(ReadOnlySpan<char> stat)
    {
        // comm can itself contain spaces and closing parentheses. fields 3, 9 and 22
        // are state, flags and start time in clock ticks since boot.
        var end = stat.LastIndexOf(')');
        Span<Range> fields = stackalloc Range[21];
        if (end < 0)
            return null;
        var rest = stat[(end + 1)..];
        if (rest.Split(fields, ' ', StringSplitOptions.RemoveEmptyEntries) < 20
            || !uint.TryParse(rest[fields[6]], out var flags)
            || !ulong.TryParse(rest[fields[19]], out var start))
            return null;

        const uint forkNoExec = 0x40; // PF_FORKNOEXEC survives reparenting, but not exec
        return new(start, (flags & forkNoExec) != 0, rest[fields[0]] is "Z" or "X");
    }

    static ProcessStat? ReadStat(string directoryPath)
    {
        try { return ParseStat(File.ReadAllText(Path.Combine(directoryPath, "stat"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    static bool IsCoreDumping(string directoryPath)
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(directoryPath, "status")))
                if (line.StartsWith("CoreDumping:", StringComparison.Ordinal))
                    return line.AsSpan("CoreDumping:".Length).Trim() is "1";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    static bool MatchesProcessName(string processName, string? comm, string? executablePath)
    {
        if (MatchesComm(processName, comm))
            return true;

        return MatchesProcessName(processName, Path.GetFileName(executablePath))
               || MatchesProcessName(processName, Path.GetFileNameWithoutExtension(executablePath));
    }

    static bool MatchesComm(string processName, string? comm)
    {
        var candidate = comm.AsSpan().Trim();
        if (candidate.Equals(processName.AsSpan(), StringComparison.OrdinalIgnoreCase))
            return true;

        var extensionOffset = candidate.LastIndexOf('.');
        return extensionOffset > 0
               && candidate[..extensionOffset].Equals(
                   processName.AsSpan(),
                   StringComparison.OrdinalIgnoreCase
               );
    }

    static bool MatchesProcessName(string processName, string? candidate)
        => !string.IsNullOrWhiteSpace(candidate)
           && string.Equals(candidate, processName, StringComparison.OrdinalIgnoreCase);

    static string? TryReadExecutablePath(string directoryPath)
    {
        try
        {
            var target = File.ResolveLinkTarget(Path.Combine(directoryPath, "exe"), false);
            return target?.FullName;
        }
        catch
        {
            return null;
        }
    }

    static string? TryReadComm(string directoryPath)
    {
        try
        {
            var processName = File.ReadAllText(Path.Combine(directoryPath, "comm"));
            return string.IsNullOrWhiteSpace(processName) ? null : processName;
        }
        catch
        {
            return null;
        }
    }

    static string? TryReadCommandLine(string directoryPath, out string? argv0, ReadOnlySpan<byte> suffix = default)
    {
        argv0 = null;
        try
        {
            var bytes = File.ReadAllBytes(Path.Combine(directoryPath, "cmdline"));
            if (bytes.Length == 0 || !bytes.AsSpan().EndsWith(suffix))
                return null;
            var terminator = Array.IndexOf(bytes, (byte)0);
            argv0 = Encoding.UTF8.GetString(bytes, 0, terminator < 0 ? bytes.Length : terminator);

            var builder = new StringBuilder(bytes.Length);
            var argumentStart = 0;
            for (var index = 0; index < bytes.Length; index++)
            {
                if (bytes[index] != 0)
                    continue;

                AppendArgument(bytes.AsSpan(argumentStart, index - argumentStart), builder);
                argumentStart = index + 1;
            }

            if (argumentStart < bytes.Length)
                AppendArgument(bytes.AsSpan(argumentStart), builder);

            return builder.Length == 0 ? null : builder.ToString();
        }
        catch
        {
            return null;
        }
    }

    static void AppendArgument(ReadOnlySpan<byte> argumentBytes, StringBuilder builder)
    {
        if (argumentBytes.Length == 0)
            return;

        if (builder.Length > 0)
            builder.Append(' ');

        var argument = Encoding.UTF8.GetString(argumentBytes);
        if (!RequiresQuoting(argument))
        {
            builder.Append(argument);
            return;
        }

        builder.Append('"');
        foreach (var character in argument)
        {
            if (character is '\\' or '"')
                builder.Append('\\');

            builder.Append(character);
        }

        builder.Append('"');
    }

    static bool RequiresQuoting(string value)
    {
        foreach (var character in value)
            if (char.IsWhiteSpace(character) || character is '"' or '\\')
                return true;

        return value.Length == 0;
    }
}
#endif
