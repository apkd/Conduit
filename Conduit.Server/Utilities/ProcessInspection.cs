using System.Diagnostics;

namespace Conduit;

static class ProcessInspection
{
    internal static bool MatchesReportedId(int processId, int reportedId)
    {
        if (processId == reportedId)
            return true;
        if (!OperatingSystem.IsLinux())
            return false;

        // a sandboxed Editor reports the innermost PID, not the one the server must wait on
        try
        {
            foreach (var line in File.ReadLines($"/proc/{processId}/status"))
                if (line.StartsWith("NSpid:", StringComparison.Ordinal))
                    return int.TryParse(line.AsSpan(line.LastIndexOf('\t') + 1), out var inner) && inner == reportedId;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>
    /// Gets a live <see cref="Process"/> instance when the process still exists and is accessible.
    /// </summary>
    internal static Process? TryGetProcess(int processId)
    {
        try
        {
            var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                process.Dispose();
                return null;
            }

            return process;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the working directory of a process on Linux.
    /// </summary>
    internal static string? TryGetWorkingDirectory(int processId)
    {
        try
        {
            return OperatingSystem.IsLinux() ? File.ResolveLinkTarget($"/proc/{processId}/cwd", returnFinalTarget: false)?.FullName : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the executable path for a process when the platform allows it.
    /// </summary>
    internal static string? TryGetProcessPath(Process? process)
    {
        if (process == null)
            return null;

        try
        {
            return process.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

}
