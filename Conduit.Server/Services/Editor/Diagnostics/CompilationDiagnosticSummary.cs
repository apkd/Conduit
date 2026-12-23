namespace Conduit;

readonly record struct CompilationDiagnosticSummary(
    int ErrorCount,
    int WarningCount,
    string? ErrorText,
    string? WarningText
)
{
    internal static CompilationDiagnosticSummary Empty => default;
    internal bool HasAnyDiagnostics => ErrorCount > 0 || WarningCount > 0;

    /// <summary>Whether Unity can replace the obsolete API calls that caused errors, and then compile again.</summary>
    internal bool HasUpgradableErrors => ErrorText?.Contains("(UnityUpgradable)", StringComparison.Ordinal) == true;
}
