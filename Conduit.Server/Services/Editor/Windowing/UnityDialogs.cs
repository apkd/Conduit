namespace Conduit;

/// <summary>
/// Answers native dialogs, which stop Unity's main thread until someone answers them.
/// Script updates are accepted. Other dialogs are closed, which Unity treats like a click on Cancel.
/// </summary>
sealed class UnityDialogs(Func<IEnumerable<UnityWindowTitleSignal>> find, Action<nint> close, Action<nint> accept)
{
    const int MaxAttempts = 5;
    internal const string ScriptUpdateTitle = "Script Updating Consent";
    static readonly TimeSpan pollInterval = TimeSpan.FromSeconds(1);

    readonly List<string> titles = [];
    nint current;
    int attempts;

    internal UnityDialogs(Func<int?> findEditor)
        : this(
            () => Find(findEditor()),
            window => UnityWindowTitleProbe.Close(findEditor() ?? 0, window),
            window => UnityWindowTitleProbe.PressEnter(findEditor() ?? 0, window)
        ) { }

    /// <summary>Whether a dialog stays open although it was answered.</summary>
    internal bool Stuck => attempts > MaxAttempts;

    /// <summary>Lists the dialogs that opened and what happened to them.</summary>
    internal string? Report => titles.Count == 0 ? null
        : string.Join('\n', titles.SkipLast(Stuck ? 1 : 0).GroupBy(title => title).Select(DescribeAnswered)
            .Concat(titles.TakeLast(Stuck ? 1 : 0).Select(title =>
                $"The Unity \"{title}\" dialog does not close. Unity waits until someone answers it.")));

    static string DescribeAnswered(IGrouping<string, string> dialogs)
        => $"Responded \"{(dialogs.Key == ScriptUpdateTitle ? "Yes" : "Cancel")}\" to the Unity \"{dialogs.Key}\" dialog{(dialogs.Count() > 1 ? $" {dialogs.Count()} times" : "")}.";

    /// <summary>Finds open dialogs. The Safe Mode prompt is reported as compile errors instead.</summary>
    internal static IEnumerable<UnityWindowTitleSignal> Find(int? processId)
        => processId is { } id ? AnswerableDialogs(UnityWindowTitleProbe.ReadProcessWindowTitles(id)) : [];

    // X11 can give one dialog several titles. Leave the Editor to the user while it shows the terms.
    internal static IEnumerable<UnityWindowTitleSignal> AnswerableDialogs(IReadOnlyList<UnityWindowTitleSignal> windows)
        => windows.Any(window => window.Title == UnityWindowTitleClassifier.TermsTitle) ? []
            : windows.Where(window => window.IsDialog && !UnityWindowTitleClassifier.IsSafeModeTitle(window.Title));

    /// <summary>Answers an open dialog. Returns whether there was one.</summary>
    internal bool Answer()
    {
        if (find().FirstOrDefault() is not { Title: not null } dialog)
        {
            (current, attempts) = (0, 0);
            return false;
        }

        if (dialog.Window != current)
        {
            (current, attempts) = (dialog.Window, 0);
            titles.Add(ConduitText.RemoveControlCharacters(dialog.Title));
        }
        attempts++;
        // "Yes" is the default button of this dialog
        (dialog.Title == ScriptUpdateTitle ? accept : close)(dialog.Window);
        return true;
    }

    /// <summary>Answers dialogs until the work ends. Returns false if one of them stays open.</summary>
    internal async Task<bool> AnswerWhileAsync(Task work, TimeSpan? interval = null)
    {
        var poll = interval ?? pollInterval;
        var wait = poll;
        while (await Task.WhenAny(work, Task.Delay(wait)) != work)
        {
            // code that opens one dialog after another should not wait for the full interval each time
            wait = Answer() ? poll / 5 : poll;
            if (Stuck)
                return false;
        }
        return true;
    }
}
