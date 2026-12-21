namespace OFPlayer.Community;

public sealed partial class MainWindow
{
    internal void OpenCapsuleSettings()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainWindow.Capsule.OpenCapsuleSettings");
        if (closing) return;
        if (immersiveActive) ExitImmersive();
        RestoreFromTray();
        ShowPage(ShellPage.Settings);
        SettingsPage.ShowCapsuleSettings();
        BringWindowToForeground();
    }
}
