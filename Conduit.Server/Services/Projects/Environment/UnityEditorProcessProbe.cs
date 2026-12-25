using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Conduit;

static partial class UnityEditorProcessProbe
{
    [GeneratedRegex("-(?:projectPath|createproject)\\s+(?:\"(?<path>[^\"]+)\"|(?<path>\\S+))", RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex EditorProjectPathArgumentRegex();

    [GeneratedRegex("(?:^|\\s)(?:-adb2(?:\\s|$)|-parentPid(?:\\s|$)|-name\\s+\"?AssetImportWorker)", RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex AuxiliaryUnityProcessArgumentRegex();

    /// <summary>Describes the window that keeps Unity from starting, if there is one.</summary>
    internal static string? TryReadStartupDiagnostic(UnityProjectEnvironmentSnapshot snapshot)
    {
        if (snapshot.MatchedProcess is not { } process)
            return null;

        var window = UnityWindowTitleProbe.TryFindMatchingProcessWindowTitle(
            process.ProcessId,
            static title => title == UnityWindowTitleClassifier.TermsTitle || UnityWindowTitleClassifier.IsSafeModeTitle(title)
        );
        return window?.Title switch
        {
            null                                  => null,
            UnityWindowTitleClassifier.TermsTitle => UnityProjectEnvironmentProbe.TermsDiagnostic,
            _                                     => UnityProjectEnvironmentProbe.SafeModeDiagnostic,
        };
    }

    internal static int? ResolveEditorProcessId(UnityProjectEnvironmentSnapshot snapshot, BridgeProjectHandshake? handshake = null)
    {
        if (handshake?.EditorProcessId > 0)
            return handshake.EditorProcessId;

        return snapshot.MatchedProcess?.ProcessId;
    }

    internal static UnityEditorProcessRuntimeInfo? TryReadProcessRuntime(int? processId)
    {
        if (processId is not > 0)
            return null;

        try
        {
            using var process = Process.GetProcessById(processId.Value);
            if (process.HasExited)
                return null;

            return new(process.Id, new DateTimeOffset(process.StartTime));
        }
        catch
        {
            return null;
        }
    }

    internal static Process? FindRestartProcess(UnityProjectEnvironmentSnapshot snapshot, BridgeProjectHandshake? handshake)
    {
        // the project command line identifies the host PID even when Unity reports its PID inside a sandbox
        if (snapshot.MatchedProcess is { } matched)
            return ProcessInspection.TryGetProcess(matched.ProcessId);
        if (handshake is not { EditorProcessId: > 0 })
            return null;

        // a namespace-local PID can collide with another Editor's host PID.
        // without -projectPath only a unique bridge match identifies the Editor.
        int? candidate = null;
        foreach (var process in QueryUnityProcesses())
        {
            if (process.CommandLine is not { } args || EditorProjectPathArgumentRegex().IsMatch(args) || IsAuxiliary(process)
                || !ProcessInspection.MatchesReportedId(process.ProcessId, handshake.EditorProcessId))
                continue;
            if (candidate.HasValue)
                return null;
            candidate = process.ProcessId;
        }
        return candidate is { } pid ? ProcessInspection.TryGetProcess(pid) : null;
    }

    internal static UnityProjectProcessInfo? FindMatchingProjectProcess(
        IReadOnlyList<UnityProjectProcessInfo> runningUnityProcesses,
        string projectPath
    )
    {
        var normalizedProjectPath = ProjectPathNormalizer.Normalize(projectPath);
        foreach (var processInfo in runningUnityProcesses)
            if (MatchesProject(processInfo, normalizedProjectPath))
                return processInfo;

        return null;
    }

    internal static bool MatchesProject(UnityProjectProcessInfo process, string normalizedProjectPath)
    {
        if (IsAuxiliary(process))
            return false;

        var path = UnityProjectMetadata.TryExtractProjectPathFromCommandLine(
            process.CommandLine, EditorProjectPathArgumentRegex(), () => ProcessInspection.TryGetWorkingDirectory(process.ProcessId));
        return path != null && ProjectPathComparer.Instance.Equals(path, normalizedProjectPath);
    }

    /// <summary>Recognizes import workers, which use the Editor executable and repeat their parent's project path.</summary>
    internal static bool IsAuxiliary(UnityProjectProcessInfo process) =>
        AuxiliaryUnityProcessArgumentRegex().IsMatch(process.CommandLine ?? "");

    internal static UnityProjectProcessInfo[] QueryUnityProcesses()
    {
        try
        {
            if (ProcessQuery.TryQueryProcessesByName("Unity", out var nativeProcesses))
                return nativeProcesses;

            if (!OperatingSystem.IsWindows())
                return [];

            var powerShellPath = WindowsPowerShell.ExecutablePath;
            using var process = Process.Start(
                new ProcessStartInfo(powerShellPath)
                {
                    Arguments = "-NoProfile -NonInteractive -Command \"$ErrorActionPreference='Stop'; Get-CimInstance Win32_Process -Filter \\\"name = 'Unity.exe'\\\" | Select-Object ProcessId,ExecutablePath,CommandLine | ConvertTo-Json -Compress\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                }
            );

            if (process == null)
                return [];

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
                return [];

            using var document = JsonDocument.Parse(output);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return ToProcessInfo(document.RootElement) is { } processInfo ? [processInfo] : [];

            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            var processes = new List<UnityProjectProcessInfo>();
            foreach (var element in document.RootElement.EnumerateArray())
                if (ToProcessInfo(element) is { } processInfo)
                    processes.Add(processInfo);

            return processes.Count == 0 ? [] : processes.ToArray();
        }
        catch
        {
            return [];
        }
    }

    static UnityProjectProcessInfo? ToProcessInfo(JsonElement element)
    {
        if (!element.TryGetProperty("ProcessId", out var processIdElement))
            return null;

        var processId = processIdElement.GetInt32();
        var executablePath = element.TryGetProperty("ExecutablePath", out var executablePathElement)
            ? executablePathElement.GetString()
            : null;

        var commandLine = element.TryGetProperty("CommandLine", out var commandLineElement)
            ? commandLineElement.GetString()
            : null;

        return new(processId, executablePath, commandLine);
    }
}
