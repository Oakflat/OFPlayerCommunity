using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using Windows.Graphics;

namespace OFPlayer.Community;

/// <summary>
/// Edge-to-edge fullscreen, borderless work-area maximized, and floating immersive window
/// presentation shared by Video fullscreen and Music immersive mode.
/// </summary>
public sealed partial class MainWindow
{
    private enum ShellWindowStage
    {
        Normal,
        FullScreen,
        WorkAreaBorderless,
        FloatingImmersive,
    }

    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const uint WsCaption = 0x00C00000;
    private const uint WsBorder = 0x00800000;
    private const uint WsDlgFrame = 0x00400000;
    private const uint WsThickFrame = 0x00040000;
    private const uint WsSysMenu = 0x00080000;
    private const uint WsMinimizeBox = 0x00020000;
    private const uint WsMaximizeBox = 0x00010000;
    private const uint WsExDlgModalFrame = 0x00000001;
    private const uint WsExWindowEdge = 0x00000100;
    private const uint WsExClientEdge = 0x00000200;
    private const uint WsExStaticEdge = 0x00020000;
    private const uint NormalOverlappedStyleBits = WsCaption | WsSysMenu | WsThickFrame | WsMinimizeBox | WsMaximizeBox;
    private const uint BorderlessStripStyleMask = WsCaption | WsBorder | WsDlgFrame | WsThickFrame | WsSysMenu | WsMinimizeBox | WsMaximizeBox;
    private const uint BorderlessStripExStyleMask = WsExDlgModalFrame | WsExWindowEdge | WsExClientEdge | WsExStaticEdge;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const uint DwmwcpDefault = 0;
    private const uint DwmwcpDoNotRound = 1;
    private const uint DwmwaColorNone = 0xFFFFFFFE;
    private const uint DwmwaColorDefault = 0xFFFFFFFF;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpNoOwnerZOrder = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref uint value, int size);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern uint GetWindowLongW(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern uint SetWindowLongW(nint hwnd, int index, uint newLong);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hwnd, ref NativePoint point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint parent, nint childAfter, string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    private ShellWindowStage shellWindowStage = ShellWindowStage.Normal;
    private bool customTitleBarExtended = true;
    private bool strippedWorkAreaFrame;
    private uint savedWorkAreaStyle;
    private uint savedWorkAreaExStyle;
    private bool windowMaximizedBeforeImmersive;
    private bool immersiveMaximizedWorkArea;
    private PointInt32 windowPositionBeforeImmersive;

    private void InitializeFullScreenGuard()
    {
        AppWindow.Changed += (_, args) =>
        {
            if (closing || shellWindowStage == ShellWindowStage.Normal) return;
            if (!args.DidSizeChange && !args.DidPositionChange && !args.DidPresenterChange) return;
            if (shellWindowStage is ShellWindowStage.FullScreen or ShellWindowStage.WorkAreaBorderless)
                SetDwmEdgeToEdge(noRoundCorners: true, noBorderColor: true);
            AlignContentBridgeToClient();
        };
    }

    private void SetDwmEdgeToEdge(bool noRoundCorners, bool noBorderColor)
    {
        var hwnd = Hwnd;
        if (hwnd == 0) return;
        var corner = noRoundCorners ? DwmwcpDoNotRound : DwmwcpDefault;
        var border = noBorderColor ? DwmwaColorNone : DwmwaColorDefault;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(uint));
        _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(uint));
    }

    private void SetCustomTitleBarExtended(bool extended)
    {
        if (customTitleBarExtended == extended) return;
        customTitleBarExtended = extended;
        if (!extended)
        {
            ExtendsContentIntoTitleBar = false;
            if (AppWindowTitleBar.IsCustomizationSupported())
                AppWindow.TitleBar.ExtendsContentIntoTitleBar = false;
            try
            {
                InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
                    .SetRegionRects(NonClientRegionKind.Passthrough, Array.Empty<RectInt32>());
            }
            catch { }
            return;
        }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        if (AppWindowTitleBar.IsCustomizationSupported())
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        ApplyCaptionTheme();
        DispatcherQueue.TryEnqueue(SyncTitleBarInsets);
    }

    private RectInt32 CurrentMonitorOuterBounds() =>
        DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).OuterBounds;

    private RectInt32 CurrentMonitorWorkArea() =>
        DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;

    private void AlignContentBridgeToClient()
    {
        var hwnd = Hwnd;
        if (hwnd == 0 || !GetClientRect(hwnd, out var client) || client.Right <= 0 || client.Bottom <= 0) return;
        var bridge = FindWindowExW(hwnd, 0, "Microsoft.UI.Content.DesktopChildSiteBridge", null);
        if (bridge == 0 || !GetWindowRect(bridge, out var br)) return;
        var origin = new NativePoint();
        if (!ClientToScreen(hwnd, ref origin)) return;

        var relLeft = br.Left - origin.X;
        var relTop = br.Top - origin.Y;
        var relW = br.Right - br.Left;
        var relH = br.Bottom - br.Top;
        if (relLeft != 0 || relTop != 0 || relW != client.Right || relH != client.Bottom)
        {
            _ = SetWindowPos(bridge, 0, 0, 0, client.Right, client.Bottom,
                SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
        }
    }

    private void EnforceExactWindowBounds(RectInt32 target, bool includeFrameChanged)
    {
        var hwnd = Hwnd;
        if (hwnd == 0 || target.Width <= 0 || target.Height <= 0) return;
        if (!GetWindowRect(hwnd, out var wr) ||
            wr.Left != target.X || wr.Top != target.Y ||
            wr.Right - wr.Left != target.Width || wr.Bottom - wr.Top != target.Height)
        {
            var flags = SwpNoZOrder | SwpNoActivate | (includeFrameChanged ? SwpFrameChanged : 0u);
            _ = SetWindowPos(hwnd, 0, target.X, target.Y, target.Width, target.Height, flags);
        }
    }

    private void StripWorkAreaWin32Frame()
    {
        var hwnd = Hwnd;
        if (hwnd == 0) return;
        var style = GetWindowLongW(hwnd, GwlStyle);
        var exStyle = GetWindowLongW(hwnd, GwlExStyle);
        if (!strippedWorkAreaFrame)
        {
            savedWorkAreaStyle = style & BorderlessStripStyleMask;
            savedWorkAreaExStyle = exStyle & BorderlessStripExStyleMask;
            strippedWorkAreaFrame = true;
        }
        var targetStyle = style & ~BorderlessStripStyleMask;
        var targetExStyle = exStyle & ~BorderlessStripExStyleMask;
        if (targetStyle != style) _ = SetWindowLongW(hwnd, GwlStyle, targetStyle);
        if (targetExStyle != exStyle) _ = SetWindowLongW(hwnd, GwlExStyle, targetExStyle);
    }

    private void RestoreWorkAreaWin32Frame(bool ensureNormalOverlapped = false)
    {
        var hwnd = Hwnd;
        if (hwnd == 0) return;
        var styleToRestore = strippedWorkAreaFrame && savedWorkAreaStyle != 0
            ? savedWorkAreaStyle
            : (ensureNormalOverlapped ? NormalOverlappedStyleBits : 0u);
        var exStyleToRestore = strippedWorkAreaFrame && savedWorkAreaExStyle != 0
            ? savedWorkAreaExStyle
            : (ensureNormalOverlapped ? WsExWindowEdge : 0u);
        strippedWorkAreaFrame = false;

        var changed = false;
        if (styleToRestore != 0)
        {
            var style = GetWindowLongW(hwnd, GwlStyle);
            var targetStyle = style | styleToRestore;
            if (targetStyle != style)
            {
                _ = SetWindowLongW(hwnd, GwlStyle, targetStyle);
                changed = true;
            }
        }
        if (exStyleToRestore != 0)
        {
            var exStyle = GetWindowLongW(hwnd, GwlExStyle);
            var targetExStyle = exStyle | exStyleToRestore;
            if (targetExStyle != exStyle)
            {
                _ = SetWindowLongW(hwnd, GwlExStyle, targetExStyle);
                changed = true;
            }
        }
        if (changed)
            _ = SetWindowPos(hwnd, 0, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    private void ApplyEdgeToEdgeFullScreen()
    {
        shellWindowStage = ShellWindowStage.FullScreen;
        EdgeToEdgeBackdropFill.Visibility = Visibility.Visible;
        ShellRoot.Clip = null;
        if (strippedWorkAreaFrame)
        {
            RestoreWorkAreaWin32Frame(ensureNormalOverlapped: true);
            if (AppWindow.Presenter is OverlappedPresenter beforeFs)
            {
                beforeFs.IsResizable = true;
                beforeFs.IsMaximizable = true;
                beforeFs.IsMinimizable = true;
                beforeFs.SetBorderAndTitleBar(true, true);
            }
        }
        SetCustomTitleBarExtended(false);
        if (AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen)
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        SetDwmEdgeToEdge(noRoundCorners: true, noBorderColor: true);
        EnsureFullScreenCoversMonitor();
    }

    private void EnsureFullScreenCoversMonitor()
    {
        var bounds = CurrentMonitorOuterBounds();
        SetDwmEdgeToEdge(noRoundCorners: true, noBorderColor: true);
        EnforceExactWindowBounds(bounds, includeFrameChanged: true);
        AlignContentBridgeToClient();

        void Settle()
        {
            if (closing || shellWindowStage != ShellWindowStage.FullScreen ||
                AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen) return;
            var latest = CurrentMonitorOuterBounds();
            EnforceExactWindowBounds(latest, includeFrameChanged: false);
            SetDwmEdgeToEdge(noRoundCorners: true, noBorderColor: true);
            AlignContentBridgeToClient();
        }

        DispatcherQueue.TryEnqueue(Settle);
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Settle);
    }

    private void ApplyMaximizedImmersiveWorkArea()
    {
        shellWindowStage = ShellWindowStage.WorkAreaBorderless;
        EdgeToEdgeBackdropFill.Visibility = Visibility.Visible;
        ShellRoot.Clip = null;
        SetCustomTitleBarExtended(false);
        if (AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped)
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;

        var workArea = CurrentMonitorWorkArea();
        if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsResizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        StripWorkAreaWin32Frame();
        SetDwmEdgeToEdge(noRoundCorners: true, noBorderColor: true);
        var hwnd = Hwnd;
        if (hwnd != 0)
        {
            _ = SetWindowPos(hwnd, 0, workArea.X, workArea.Y, workArea.Width, workArea.Height,
                SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
        AlignContentBridgeToClient();
        immersiveMaximizedWorkArea = true;

        void Settle()
        {
            if (closing || !immersiveActive || immersiveTaskbarHidden ||
                shellWindowStage != ShellWindowStage.WorkAreaBorderless) return;
            var latest = CurrentMonitorWorkArea();
            StripWorkAreaWin32Frame();
            EnforceExactWindowBounds(latest, includeFrameChanged: true);
            SetDwmEdgeToEdge(noRoundCorners: true, noBorderColor: true);
            AlignContentBridgeToClient();
        }

        DispatcherQueue.TryEnqueue(Settle);
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Settle);
    }

    private void ApplyFloatingImmersiveChrome()
    {
        shellWindowStage = ShellWindowStage.FloatingImmersive;
        immersiveMaximizedWorkArea = false;
        EdgeToEdgeBackdropFill.Visibility = Visibility.Visible;
        ShellRoot.Clip = null;
        RestoreWorkAreaWin32Frame(ensureNormalOverlapped: true);
        if (AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped)
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        SetCustomTitleBarExtended(false);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.IsMaximizable = true;
            presenter.IsMinimizable = true;
            presenter.SetBorderAndTitleBar(true, false);
        }
        SetDwmEdgeToEdge(noRoundCorners: false, noBorderColor: true);
        AlignContentBridgeToClient();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closing || shellWindowStage != ShellWindowStage.FloatingImmersive) return;
            AlignContentBridgeToClient();
        });
    }

    private void RestoreNormalShellChrome()
    {
        shellWindowStage = ShellWindowStage.Normal;
        EdgeToEdgeBackdropFill.Visibility = Visibility.Collapsed;
        TitleBar.Visibility = Visibility.Visible;
        if (ShellRoot.ActualWidth > 0 && ShellRoot.ActualHeight > 0)
        {
            ShellClip.Rect = new Rect(0, 0, ShellRoot.ActualWidth, ShellRoot.ActualHeight);
            ShellRoot.Clip = ShellClip;
        }
        if (AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped)
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        RestoreWorkAreaWin32Frame(ensureNormalOverlapped: true);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.IsMaximizable = true;
            presenter.IsMinimizable = true;
            presenter.SetBorderAndTitleBar(true, true);
        }
        SetDwmEdgeToEdge(noRoundCorners: false, noBorderColor: false);
        SetCustomTitleBarExtended(true);
        ApplyMinimumWindowSize();
        var hwnd = Hwnd;
        if (hwnd != 0)
            _ = SetWindowPos(hwnd, 0, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (closing || shellWindowStage != ShellWindowStage.Normal) return;
            ApplyCaptionTheme();
            SyncTitleBarInsets();
        });
    }
}
