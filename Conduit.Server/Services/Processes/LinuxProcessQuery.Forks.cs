#if CONDUIT_LINUX
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Conduit;

static partial class LinuxProcessQuery
{
    internal static async Task<(bool Drained, int? Launcher)> DrainForksAsync(string name, string finalArgument,
        Predicate<UnityProjectProcessInfo> matchesProject, TimeSpan timeout, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var marker = Encoding.UTF8.GetBytes($"\0{finalArgument}\0");
        List<(int Pid, ulong Start, string Args)> forks = [];
        do
        {
            ct.ThrowIfCancellationRequested();
            forks.Clear();
            int? launcher = null;
            foreach (var (path, pid) in Processes())
            {
                // a fork inherits the calling thread's name, not necessarily
                // UnityMain. match the exact argv token before decoding cmdline.
                if (TryReadCommandLine(path, out var argv0, marker) is not { } args || !matchesProject(new(pid, argv0, args)))
                    continue;
                if (ReadStat(path) is not { } stat)
                {
                    if (TryReadCommandLine(path, out _, marker) != null)
                        return (false, null); // cannot rule out a live parent
                    continue;
                }
                if (stat.Exited)
                    continue;
                if (!MatchesProcessName(name, null, argv0))
                {
                    if (!stat.Forked)
                        launcher = pid; // the detached wrapper can outlive systemd-run
                }
                else if (stat.Forked)
                    forks.Add((pid, stat.Start, args));
                else if (!IsCoreDumping(path))
                    return (false, null); // a live parent can fork normally on its way to exec
            }
            if (forks.Count == 0)
                return (true, launcher);
            foreach (var (pid, start, args) in forks)
            {
                ct.ThrowIfCancellationRequested();
                if (!TryKillFork(pid, start, args))
                    return (false, null);
            }

            // a new generation may already have forked while /proc was being enumerated
            await Task.Delay(50, ct);
        } while (Stopwatch.GetElapsedTime(started) < timeout);
        return (false, null);
    }

    static bool TryKillFork(int processId, ulong start, string args)
    {
        const int noSuchProcess = 3, sigkill = 9;
        // pin the target before revalidating its identity. never fall back to a
        // numeric PID, the launcher's process group, or a shared service cgroup.
        using var pid = PidFdOpen(434, processId, 0);
        if (pid.IsInvalid)
            return Marshal.GetLastPInvokeError() == noSuchProcess;

        var path = $"/proc/{processId}";
        if (TryReadCommandLine(path, out _) != args
            || ReadStat(path) is not { Forked: true, Exited: false } copy || copy.Start != start)
            return true;

        return PidFdSendSignal(424, pid, sigkill, 0, 0) == 0 || Marshal.GetLastPInvokeError() == noSuchProcess;
    }

    // Linux x64 syscall numbers; the glibc wrappers require glibc 2.36.
    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial SafeFileHandle PidFdOpen(nint number, int pid, uint flags);

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial nint PidFdSendSignal(nint number, SafeFileHandle pid, int signal, nint info, uint flags);
}
#endif
