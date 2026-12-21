using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace OFPlayer_WinUI.Services;

internal static class SingleInstance
{
    // Per Windows user/session, shared by installed and development builds.
    // Keep the handle for the process lifetime; the OS releases it on a crash.
    private static Mutex? instance;

    public static bool TryAcquire()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Cannot identify the current Windows user.");
        instance = new Mutex(false, @"Local\OFPlayer.Community.Instance." + sid);
        try { return instance.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    public static void NotifyAndActivate(bool showNotice = true)
    {
        // A tray-hidden XAML window has no Process.MainWindowHandle. The native
        // message window stays addressable and restores the existing session.
        if (TrayIconHost.ActivateExisting()) return;
        nint window = 0;
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(current.ProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.Id != current.Id && process.SessionId == current.SessionId && process.MainWindowHandle != 0)
                    {
                        window = process.MainWindowHandle;
                        break;
                    }
                }
                catch (InvalidOperationException) { } // Existing instance just exited.
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        if (window != 0)
        {
            if (!showNotice || IsIconic(window)) ShowWindow(window, 9); // Purchase return also restores a tray-hidden window.
            SetForegroundWindow(window);
        }
        if (showNotice) MessageBox(0, Localization.Get("app.alreadyRunning"), "OFPlayer Community", 0x40 | 0x10000);
        if (window != 0) SetForegroundWindow(window);
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint owner, string text, string caption, uint type);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);
}
