namespace Conduit;

static class UnityWindowTitleProbe
{
    internal static UnityWindowTitleSignal? TryFindMatchingProcessWindowTitle(int processId, Func<string, bool> predicate)
        => TryFindMatchingProcessWindowTitle(
            processId,
            predicate,
            TryReadMainWindowTitle(processId)
        );

    internal static UnityWindowTitleSignal? TryFindMatchingProcessWindowTitle(
        int processId,
        Func<string, bool> predicate,
        string? mainWindowTitle)
    {
        if (processId <= 0)
            return null;

        if (mainWindowTitle is not null && predicate(mainWindowTitle))
            return new(mainWindowTitle, false, "process");

        foreach (var signal in ReadProcessWindowTitles(processId, mainWindowTitle))
            if (predicate(signal.Title))
                return signal;

        return null;
    }

    internal static List<UnityWindowTitleSignal> ReadProcessWindowTitles(int processId) =>
        ReadProcessWindowTitles(processId, TryReadMainWindowTitle(processId));

    static List<UnityWindowTitleSignal> ReadProcessWindowTitles(
        int processId,
        string? mainWindowTitle)
    {
        var titles = new List<UnityWindowTitleSignal>(4);
        if (processId <= 0)
            return titles;

        // keep the cheap process api first; platform probes fill in secondary modal/progress windows.
        if (mainWindowTitle is not null)
            AddTitle(titles, mainWindowTitle, isFocused: false, "process");

        if (OperatingSystem.IsWindows())
            WindowsWindowTitleProbe.AddTitles(titles, processId);

        if (OperatingSystem.IsLinux())
        {
            var environment = LinuxProcessEnvironment.Read(processId);
            X11WindowTitleProbe.AddTitles(titles, processId, environment.GetValue("DISPLAY"));
            WaylandWindowTitleProbe.AddTitles(titles, processId, environment);
        }

        titles.Sort(static (left, right) => right.IsFocused.CompareTo(left.IsFocused));
        return titles;
    }

    /// <summary>Asks a window to close, like a click on its close button.</summary>
    internal static void Close(int processId, nint window)
    {
        if (OperatingSystem.IsWindows())
            WindowsWindowTitleProbe.Close(window);
        if (OperatingSystem.IsLinux())
            X11WindowTitleProbe.Close(LinuxProcessEnvironment.Read(processId).GetValue("DISPLAY"), window);
    }

    /// <summary>Presses Enter in a dialog, which clicks its default button. The dialog does not need the focus.</summary>
    internal static void PressEnter(int processId, nint window)
    {
        if (OperatingSystem.IsWindows())
            WindowsWindowTitleProbe.PressEnter(window);
        if (OperatingSystem.IsLinux())
            X11WindowTitleProbe.PressEnter(LinuxProcessEnvironment.Read(processId).GetValue("DISPLAY"), window);
    }

    internal static string? TryReadMainWindowTitle(int processId)
    {
        using var process = ProcessInspection.TryGetProcess(processId);
        if (process == null)
            return null;

        try
        {
            process.Refresh();
            var title = process.MainWindowTitle;
            return string.IsNullOrWhiteSpace(title)
                ? null
                : title.Trim();
        }
        catch
        {
            return null;
        }
    }

    internal static void AddTitle(
        List<UnityWindowTitleSignal> titles,
        string? title,
        bool isFocused,
        string source,
        bool isDialog = false,
        nint window = 0)
    {
        var normalizedTitle = title?.Trim();
        if (normalizedTitle is not { Length: > 0 })
            return;

        for (var index = 0; index < titles.Count; index++)
        {
            var existing = titles[index];
            if (!string.Equals(existing.Title, normalizedTitle, StringComparison.Ordinal))
                continue;

            if (isFocused && !existing.IsFocused || isDialog && !existing.IsDialog)
                titles[index] = new(existing.Title, isFocused || existing.IsFocused, source, isDialog || existing.IsDialog, isDialog ? window : existing.Window);
            return;
        }

        titles.Add(new(normalizedTitle, isFocused, source, isDialog, window));
    }
}
