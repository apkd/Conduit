using System.Runtime.InteropServices;
using System.Text;

namespace Conduit;

static class WindowsWindowTitleProbe
{
#if CONDUIT_WINDOWS
    internal static void AddTitles(List<UnityWindowTitleSignal> titles, int processId)
    {
        try
        {
            var foregroundWindow = GetForegroundWindow();
            _ = EnumWindows((window, lParam) =>
            {
                if (!IsWindowVisible(window))
                    return true;

                _ = GetWindowThreadProcessId(window, out var windowProcessId);
                if (windowProcessId != (uint)processId)
                    return true;

                if (TryReadWindowsWindowTitle(window) is { } title)
                    UnityWindowTitleProbe.AddTitle(titles, title, window == foregroundWindow, "win32", IsDialog(window), window);

                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }

    internal static void Close(nint window)
    {
        const uint closeMessage = 0x10; // WM_CLOSE
        PostMessageW(window, closeMessage, 0, 0);
    }

    internal static void PressEnter(nint window)
    {
        const uint keyDownMessage = 0x100; // WM_KEYDOWN
        const nint enterKey = 0x0d; // VK_RETURN
        PostMessageW(window, keyDownMessage, enterKey, 0);
    }

    static string? TryReadWindowsWindowTitle(IntPtr window)
    {
        var length = GetWindowTextLengthW(window);
        if (length <= 0)
            return null;

        var builder = new StringBuilder(length + 1);
        return GetWindowTextW(window, builder, builder.Capacity) > 0
            ? builder.ToString()
            : null;
    }

    static bool IsDialog(IntPtr window)
    {
        const string dialogClass = "#32770"; // message boxes, task dialogs and file panels
        var name = new StringBuilder(dialogClass.Length + 2);
        return GetClassNameW(window, name, name.Capacity) > 0 && name.ToString() == dialogClass;
    }

    delegate bool EnumWindowsCallback(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassNameW(IntPtr hWnd, StringBuilder name, int maxCount);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    static extern bool PostMessageW(IntPtr hWnd, uint message, nint wParam, nint lParam);
#else
    internal static void AddTitles(List<UnityWindowTitleSignal> titles, int processId) { }

    internal static void Close(nint window) { }

    internal static void PressEnter(nint window) { }
#endif
}
