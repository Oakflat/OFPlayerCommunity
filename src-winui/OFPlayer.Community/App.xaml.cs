using Microsoft.UI.Xaml;
using OFPlayer_WinUI.Services;

namespace OFPlayer.Community;

public partial class App : Application
{
    private static readonly HashSet<string> firstChanceSeen = new(StringComparer.Ordinal);
    private Window? window;

    internal MainWindow? MainShell => window as MainWindow;

    public App()
    {
        if (!SingleInstance.TryAcquire())
        {
            if (OpenedFiles.LaunchPath() is { } file)
            {
                try { OpenedFiles.ForwardAsync(file).GetAwaiter().GetResult(); }
                catch (Exception error)
                {
                    PreviewLog.Write("File activation failed: " + error.GetType().Name);
                    Environment.Exit(1);
                }
                SingleInstance.NotifyAndActivate(showNotice: false);
                Environment.Exit(0);
                return;
            }
            SingleInstance.NotifyAndActivate(showNotice: true);
            Environment.Exit(0);
            return;
        }

        InitializeComponent();

        if (Environment.GetEnvironmentVariable("OFPLAYER_WINUI_PERF") == "1")
        {
            try
            {
                OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Start(
                    Environment.GetEnvironmentVariable("OFPLAYER_WINUI_PERF_DIR")
                        ?? Path.Combine(Path.GetTempPath(), "ofplayer-community-perf"),
                    detailed: Environment.GetEnvironmentVariable("OFPLAYER_WINUI_PERF_DETAIL") != "light");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        ApplyThemeOverride();

        UnhandledException += (_, eventArgs) =>
            FailureText.Capture(eventArgs.Exception, "Unhandled UI operation");
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
            FailureText.Capture(eventArgs.Exception, "Unobserved background operation");

        AppDomain.CurrentDomain.FirstChanceException += (_, firstChance) =>
        {
            try
            {
                var e = firstChance.Exception;
                var site = e.TargetSite is { } method
                    ? $"{method.DeclaringType?.FullName}.{method.Name}"
                    : e.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "unknown";
                var key = $"{e.GetType().FullName}|{site}";
                lock (firstChanceSeen)
                {
                    if (firstChanceSeen.Count > 64 || !firstChanceSeen.Add(key)) return;
                }
                PreviewLog.Write($"first-chance exception: type={e.GetType().FullName}; site={site}; message={e.Message}; hr=0x{e.HResult:X8}");
            }
            catch
            {
            }
        };
    }

    private void ApplyThemeOverride()
    {
        var theme = Environment.GetEnvironmentVariable("OFPLAYER_WINUI_THEME");
        if (string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase))
            RequestedTheme = ApplicationTheme.Light;
        else if (string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase))
            RequestedTheme = ApplicationTheme.Dark;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            window = new MainWindow();
            window.Activate();
            ((MainWindow)window).InitializeOpenedPlayer(OpenedFiles.LaunchPath());
        }
        catch (Exception error)
        {
            PreviewLog.Write($"window creation failed: {error}");
            throw;
        }
    }

    internal void ApplyImmersiveTaskbarPreference() =>
        (window as MainWindow)?.ApplyImmersiveTaskbarPreference();
}
