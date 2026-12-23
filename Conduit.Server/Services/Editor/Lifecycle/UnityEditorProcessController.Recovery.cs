using System.Text;

namespace Conduit;

public sealed partial class UnityEditorProcessController
{
    /// <summary>Moves the old log away. Orphans of a killed Editor still write to it, at offsets that would pad a new one with null bytes.</summary>
    internal static void PrepareRestartLogPath(string restartLogPath)
    {
        if (string.IsNullOrWhiteSpace(restartLogPath))
            return;

        try { File.Move(restartLogPath, Path.ChangeExtension(restartLogPath, null) + "-prev.log", overwrite: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } // still open on Windows, or missing

        try
        {
            using var stream = new FileStream(
                restartLogPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete
            );
        }
        catch
        {
            // Best-effort only; restart still proceeds and may fall back to stale log content if this fails.
        }
    }

    /// <summary>Removes the file that makes every later launch stall if startup stopped while Unity created the Library folder.</summary>
    static void PrepareLibrary(string projectPath, ProjectRestartLock restartLock, StringBuilder report)
    {
        const string marker = "Library/LibraryInitializing";
        var path = Path.Combine(projectPath, marker);
        if (File.Exists(path) && restartLock.OwnsLibraryMarker)
        {
            File.Delete(path);
            report.AppendLine($"Removed `{marker}`, which an interrupted start left behind.");
        }
        restartLock.OwnsLibraryMarker = !File.Exists(path);
        if (!restartLock.OwnsLibraryMarker)
            report.AppendLine($"An interrupted start left `{marker}` behind. If Unity stalls, delete it and call `restart` again.");
    }

    static void AppendLatestCompilationDiagnostics(StringBuilder builder, CompilationDiagnosticSummary restartCompilationDiagnostics)
    {
        if (!restartCompilationDiagnostics.HasAnyDiagnostics)
            return;

        var footer = restartCompilationDiagnostics.ErrorText ?? restartCompilationDiagnostics.WarningText;
        if (string.IsNullOrWhiteSpace(footer))
            return;

        builder.AppendLine();
        builder.AppendLine(footer);
    }
}
