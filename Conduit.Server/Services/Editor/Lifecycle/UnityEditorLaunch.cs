using System.Collections.Concurrent;
using System.Diagnostics;

namespace Conduit;

static class UnityEditorLaunch
{
    static readonly ConcurrentDictionary<UnityEditorProcessRuntimeInfo, byte> watched = new();

    // a sandbox can hide /proc/pid/environ and change both the session and PID.
    // the final argument travels through wrappers and survives fork without exec.
    static string Marker(Guid id) => $"-conduitLaunch={id:N}";

    internal static void Tag(ProcessStartInfo startInfo, Guid id) =>
        startInfo.ArgumentList.Add(Marker(id));

    internal static bool Matches(UnityProjectProcessInfo? process, Guid id) =>
        id != Guid.Empty && process?.CommandLine?.EndsWith(" " + Marker(id), StringComparison.Ordinal) == true;

    // a crash can happen long after startup, with no restart request in flight.
    // if this server exits first, the next lock holder retries the same cleanup.
    internal static async Task WatchExitAsync(string projectPath, Guid id, UnityEditorProcessRuntimeInfo editor)
    {
        if (!watched.TryAdd(editor, 0))
            return;
        try
        {
            using var process = ProcessInspection.TryGetProcess(editor.ProcessId);
            if (process != null && new DateTimeOffset(process.StartTime) == editor.StartedAtUtc)
                await process.WaitForExitAsync();
            await DrainAsync(projectPath, id, CancellationToken.None);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
            or IOException or UnauthorizedAccessException) { }
        finally { watched.TryRemove(editor, out _); }
    }

    internal static async Task<bool> DrainAsync(string projectPath, Guid id, CancellationToken ct) =>
        (await RecoverAsync(projectPath, id, ct)).Drained;

    internal static Task<(bool Drained, int? Launcher)> RecoverAsync(string projectPath, Guid id, CancellationToken ct)
    {
#if CONDUIT_LINUX
        if (id != Guid.Empty)
        {
            var project = ProjectPathNormalizer.Normalize(projectPath);
            return LinuxProcessQuery.DrainForksAsync("Unity", Marker(id),
                process => UnityEditorProcessProbe.MatchesProject(process, project),
                UnityToolTimeouts.RestartShutdownKillWait, ct);
        }
#endif
        return Task.FromResult<(bool, int?)>((true, null));
    }
}
