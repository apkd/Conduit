using System.Text.RegularExpressions;

namespace Conduit;

static partial class UnityWindowTitleClassifier
{
    /// <summary>The legal terms of Unity, which each version can show once before it starts.</summary>
    internal const string TermsTitle = "Unity Editor Software Terms";

    [GeneratedRegex(
        @"^(?:Importing.*|Reloading Domain|Hold on\.\.\.|Running managed callbacks|Script preprocess.*|Compiling shader|Compiling Scripts|Package Manager|Running BuildProgram|Compiling C#.*|Postprocessing IL.*|Opening scene)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex ProgressTitleRegex();

    internal static bool IsSafeModeTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title)
        && title.Contains("Safe Mode", StringComparison.OrdinalIgnoreCase);

    internal static bool IsProgressTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title)
        && ProgressTitleRegex().IsMatch(title.Trim());
}
