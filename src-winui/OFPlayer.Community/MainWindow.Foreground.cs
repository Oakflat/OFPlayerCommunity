using System.Runtime.InteropServices;

namespace OFPlayer.Community;

public sealed partial class MainWindow
{
    private void BringWindowToForeground()
    {
        var hwnd = Hwnd;
        ForegroundNative.ShowWindow(hwnd, ForegroundNative.IsIconic(hwnd) ? 9 : 5);
        var foreground = ForegroundNative.GetForegroundWindow();
        var thread = ForegroundNative.GetWindowThreadProcessId(foreground, out _);
        var current = ForegroundNative.GetCurrentThreadId();
        var attached = thread != 0 && thread != current && ForegroundNative.AttachThreadInput(thread, current, true);
        try
        {
            ForegroundNative.BringWindowToTop(hwnd);
            ForegroundNative.SetForegroundWindow(hwnd);
            ForegroundNative.SetFocus(hwnd);
        }
        finally
        {
            if (attached) ForegroundNative.AttachThreadInput(thread, current, false);
        }
        if (ForegroundNative.GetForegroundWindow() != hwnd)
        {
            const uint flags = 0x0001 | 0x0002 | 0x0040;
            ForegroundNative.SetWindowPos(hwnd, new nint(-1), 0, 0, 0, 0, flags);
            ForegroundNative.SetWindowPos(hwnd, new nint(-2), 0, 0, 0, 0, flags);
            ForegroundNative.SetForegroundWindow(hwnd);
        }
        Activate();
    }

    private static class ForegroundNative
    {
        [DllImport("user32.dll")] internal static extern bool IsIconic(nint hwnd);
        [DllImport("user32.dll")] internal static extern bool ShowWindow(nint hwnd, int command);
        [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
        [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] internal static extern bool AttachThreadInput(uint from, uint to, bool attach);
        [DllImport("user32.dll")] internal static extern bool BringWindowToTop(nint hwnd);
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint hwnd);
        [DllImport("user32.dll")] internal static extern nint SetFocus(nint hwnd);
        [DllImport("user32.dll")] internal static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    }
}
