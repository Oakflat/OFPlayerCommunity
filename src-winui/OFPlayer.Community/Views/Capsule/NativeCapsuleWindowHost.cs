using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Services;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace OFPlayer_WinUI.Views.Capsule;

/// <summary>
/// Route A native WinUI 3 floating capsule window host: transparent per-pixel alpha
/// borderless topmost popup with non-activating mouse/pointer clicks, rounded-pill
/// mouse passthrough, 10ms physical-pointer dragging, 28 DIP default snap, and
/// persistent position storage.
/// </summary>
internal sealed class NativeCapsuleWindowHost : IDisposable
{
    private const nuint ParentSubclassId = 0xCA50;
    private const nuint ChildSubclassId = 0xCA52;
    private const nuint DragTimerId = 0xCA51;
    private const long PassthroughExStyle = 0x00080020L; // WS_EX_LAYERED | WS_EX_TRANSPARENT
    private static readonly nint HwndTopmost = new(-1);
    private const long WsExTopmost = 0x00000008L;
    private const uint SwpNoMove = 0x0002, SwpNoSize = 0x0001, SwpNoActivate = 0x0010, SwpNoOwnerZOrder = 0x0200;
    private const uint TopmostFlags = SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder;
    private const uint EventSystemForeground = 0x0003, WineventOutOfContext = 0, WineventSkipOwnProcess = 2;

    private static readonly Dictionary<nint, NativeCapsuleWindowHost> LiveHosts = new();
    private readonly SubclassProc parentSubclassDelegate;
    private readonly SubclassProc childSubclassDelegate;
    private readonly WinEventProc foregroundProc;
    private nint foregroundHook;
    private bool assertingTopmost;
    private readonly List<nint> subclassedChildren = new();
    private readonly Window window;
    private readonly UISettings uiSettings = new();
    private readonly CapsuleLifetime lifetime = new();
    private readonly CapsulePointerRegion pointerRegion = new();
    private readonly DispatcherQueueTimer mouseTimer;
    private readonly string dataRoot;

    private bool allowClose;
    private bool closed;
    private bool ignoresMouse;
    private bool lastPointerInside;
    private double hitWidth = CapsuleLayoutMetrics.LineMaxWidth;
    private double collapsedHitHeight = CapsulePointerRegion.DefaultCollapsedHeight;
    private double expandedHitHeight = CapsulePointerRegion.DefaultExpandedHeight;
    private bool expanded;
    private bool hasSavedOrPlacedPosition;

    private TaskCompletionSource? dragCompletion;
    private long dragStartedAt;
    private double dragPerfStarted;
    private double previousDragPerfTick;
    private PointInt32 dragStartPosition;
    private Win32Point dragOrigin;
    private int dragMoveCount;
    private int dragAppliedCount;

    public nint Handle { get; }
    public AppWindow AppWindow => window.AppWindow;
    public DispatcherQueue DispatcherQueue { get; } = DispatcherQueue.GetForCurrentThread();
    public bool IsRequested => lifetime.Requested;
    public bool IsShown => lifetime.Visible;
    public static int LiveWindowCount => LiveHosts.Count;
    public double TextScaleFactor => Math.Clamp(uiSettings.TextScaleFactor, 1.0, 2.25);

    public double RasterScale
    {
        get
        {
            var dpi = GetDpiForWindow(Handle);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
    }

    public double ContentScale => RasterScale * TextScaleFactor;

    public event EventHandler? Closed;
    public event Action<double>? TextScaleChanged;
    public event Action? DragEnded;
    public event Action<bool, bool>? PointerInsideChanged;

    public NativeCapsuleWindowHost(UIElement content, string dataRoot)
    {
        this.dataRoot = dataRoot;
        parentSubclassDelegate = ParentWndProc;
        childSubclassDelegate = ChildWndProc;
        foregroundProc = OnForegroundChanged;

        window = new Window
        {
            Content = content,
            SystemBackdrop = new TransparentCapsuleBackdrop(),
        };

        var presenter = OverlappedPresenter.CreateForContextMenu();
        presenter.IsAlwaysOnTop = true;
        presenter.SetBorderAndTitleBar(false, false);
        window.AppWindow.SetPresenter(presenter);
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.Title = Localization.Get("capsule.title");

        Handle = Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
        LiveHosts[Handle] = this;

        ApplyPopupNoActivateStyles();
        ConfigureDwmTransparency();
        SetWindowSubclass(Handle, parentSubclassDelegate, ParentSubclassId, 0);

        window.AppWindow.Closing += (_, args) =>
        {
            if (allowClose) return;
            args.Cancel = true;
            Hide();
        };
        window.Closed += (_, _) => HandleWindowClosed();

        uiSettings.TextScaleFactorChanged += OnTextScaleFactorChanged;
        mouseTimer = DispatcherQueue.CreateTimer();
        mouseTimer.Interval = TimeSpan.FromMilliseconds(32);
        mouseTimer.Tick += (_, _) => { if (dragCompletion is null) UpdateMousePassthrough(); };

        lifetime.Loaded();
        RestoreOrPlaceDefaultPosition();
        foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, 0, foregroundProc, 0, 0,
            WineventOutOfContext | WineventSkipOwnProcess);
        if (foregroundHook == 0) PreviewLog.Write($"capsule foreground hook failed: {Marshal.GetLastWin32Error()}");
        PreviewLog.Write($"capsule native WinUI host created: 0x{Handle:X}");
    }

    public void UpdateTitle(string title)
    {
        if (!closed) window.AppWindow.Title = title;
    }

    public void Show()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("NativeCapsuleWindowHost.Show");
        if (closed) return;
        if (!hasSavedOrPlacedPosition) RestoreOrPlaceDefaultPosition();
        lifetime.Show();
        AssertTopmost();
        window.AppWindow.Show(false);
        ApplyPopupNoActivateStyles();
        EnsureChildrenSubclassed();
        UpdateMousePassthrough();
        mouseTimer.Start();
    }

    public void Hide()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("NativeCapsuleWindowHost.Hide");
        if (closed) return;
        EndDrag(commitPosition: false);
        lifetime.Hide();
        mouseTimer.Stop();
        lastPointerInside = false;
        SetMousePassthrough(false);
        window.AppWindow.Hide();
        ShowWindow(Handle, 0);
    }

    public void Dispose()
    {
        if (closed) return;
        allowClose = true;
        RemoveForegroundHook();
        EndDrag(commitPosition: false);
        mouseTimer.Stop();
        window.Close();
    }

    public void MoveForReview(int x, int y)
    {
        if (closed) return;
        hasSavedOrPlacedPosition = true;
        AppWindow.Move(new PointInt32(x, y));
        AssertTopmost();
    }

    public void ResetPosition()
    {
        if (closed) return;
        EndDrag(commitPosition: false);
        CapsulePositionStore.Clear(dataRoot);
        PlaceOnPrimaryTopCenter();
    }

    public void SetHitRegion(double width, bool isExpanded, double collapsedHeight, double expandedHeight)
    {
        hitWidth = double.IsFinite(width) ? Math.Clamp(width, 1, CapsuleLayoutMetrics.LineMaxWidth) : CapsuleLayoutMetrics.LineMaxWidth;
        collapsedHitHeight = collapsedHeight;
        expandedHitHeight = expandedHeight;
        expanded = isExpanded;
        UpdateMousePassthrough();
    }

    public Task StartDraggingAsync(double? clientDipX = null, double? clientDipY = null)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("NativeCapsuleWindowHost.StartDraggingAsync");
        if (closed || !lifetime.Visible || (GetAsyncKeyState(1) & 0x8000) == 0 || !GetCursorPos(out var pointer))
        {
            DragEnded?.Invoke();
            return Task.CompletedTask;
        }
        if (dragCompletion is not null) return dragCompletion.Task;
        if (!GetWindowRect(Handle, out var startBounds))
        {
            DragEnded?.Invoke();
            return Task.CompletedTask;
        }

        dragCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = dragCompletion.Task;
        dragStartedAt = Environment.TickCount64;
        dragPerfStarted = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.NowMs;
        previousDragPerfTick = 0;
        dragStartPosition = new(startBounds.Left, startBounds.Top);
        dragOrigin = pointer;
        dragMoveCount = 0;
        dragAppliedCount = 0;
        SetMousePassthrough(false);

        if (SetTimer(Handle, DragTimerId, 10, 0) == 0)
        {
            EndDrag(commitPosition: false);
            return Task.CompletedTask;
        }

        ApplyDragPosition(pointer);
        return completion;
    }

    private void EndDrag(bool commitPosition)
    {
        var completion = dragCompletion;
        KillTimer(Handle, DragTimerId);
        dragCompletion = null;
        if (completion is null) return;

        var gesture = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Activity("gesture.capsule.move", dragPerfStarted, "gesture");
        OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Sample("capsule.drag.appliedMoves", dragAppliedCount, gesture);
        if (commitPosition && !closed) CommitDraggedPosition();
        AssertTopmost();
        completion.TrySetResult();
        DragEnded?.Invoke();
        UpdateMousePassthrough();
        GetWindowRect(Handle, out var pos);
        PreviewLog.Write($"capsule native drag end: elapsedMs={Environment.TickCount64 - dragStartedAt}; moves={dragMoveCount}; applied={dragAppliedCount}; delta={pos.Left - dragStartPosition.X},{pos.Top - dragStartPosition.Y}");
    }

    private void UpdateDrag()
    {
        if (dragCompletion is null) return;
        var now = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.NowMs;
        if (previousDragPerfTick > 0)
            OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Sample("capsule.drag.timerGapMs", now - previousDragPerfTick);
        previousDragPerfTick = now;

        if (closed || !lifetime.Visible || (GetAsyncKeyState(27) & 0x8000) != 0 || !GetCursorPos(out var pointer))
        {
            EndDrag(commitPosition: false);
            return;
        }

        ApplyDragPosition(pointer);
        if ((GetAsyncKeyState(1) & 0x8000) == 0) EndDrag(commitPosition: true);
    }

    private void ApplyDragPosition(Win32Point pointer)
    {
        if (dragCompletion is null || closed || !lifetime.Visible) return;
        dragMoveCount++;
        var x = dragStartPosition.X + pointer.X - dragOrigin.X;
        var y = dragStartPosition.Y + pointer.Y - dragOrigin.Y;
        if (!GetWindowRect(Handle, out var before) || (before.Left == x && before.Top == y)) return;
        if (!SetWindowPos(Handle, HwndTopmost, x, y, 0, 0, SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder)) return;
        if (GetWindowRect(Handle, out var after) && (after.Left != before.Left || after.Top != before.Top))
            dragAppliedCount++;
    }

    private void CommitDraggedPosition()
    {
        if (!GetWindowRect(Handle, out var rect)) return;
        var scale = RasterScale;
        var widthPx = rect.Right - rect.Left;
        var primary = DisplayArea.Primary;
        if (primary is not null)
        {
            var work = primary.WorkArea;
            var (defX, defY) = CapsuleLayoutMetrics.ResolveDefaultPosition(work.X, work.Y, work.Width, widthPx, scale);
            var thresholdPx = (int)Math.Round(CapsuleLayoutMetrics.DefaultSnapThresholdPx * scale);
            var (snapped, snapX, snapY) = CapsuleLayoutMetrics.SnapPositionToDefault(rect.Left, rect.Top, defX, defY, thresholdPx);
            if (snapped)
            {
                CapsulePositionStore.Clear(dataRoot);
                AppWindow.Move(new PointInt32(snapX, snapY));
                PreviewLog.Write($"capsule native position snapped to default: ({snapX},{snapY})");
                return;
            }
        }

        var logicalX = Math.Round(rect.Left / scale);
        var logicalY = Math.Round(rect.Top / scale);
        try { CapsulePositionStore.Save(dataRoot, logicalX, logicalY); }
        catch (Exception error) { PreviewLog.Write($"capsule position save failed: {error.GetType().Name}: {error.Message}"); }
    }

    private void RestoreOrPlaceDefaultPosition()
    {
        if (Environment.GetEnvironmentVariable("OFPLAYER_WINUI_CAPSULE_AUTOTEST") == "1")
        {
            SizeWindowToContentScale(preserveCenter: false);
            return;
        }

        var scale = RasterScale;
        var (widthPx, heightPx) = ComputeWindowSizePx();
        if (CapsulePositionStore.TryLoad(dataRoot, out var logicalX, out var logicalY))
        {
            var physX = (int)Math.Round(logicalX * scale);
            var physY = (int)Math.Round(logicalY * scale);
            var display = DisplayArea.GetFromPoint(new PointInt32(physX + widthPx / 2, physY + heightPx / 2), DisplayAreaFallback.Primary);
            if (display is not null)
            {
                var bounds = display.OuterBounds;
                var (clampedX, clampedY) = CapsuleLayoutMetrics.ClampPositionToBounds(
                    physX, physY, widthPx, heightPx, bounds.X, bounds.Y, bounds.Width, bounds.Height);
                AppWindow.MoveAndResize(new RectInt32(clampedX, clampedY, widthPx, heightPx));
                AssertTopmost();
                hasSavedOrPlacedPosition = true;
                return;
            }
        }

        PlaceOnPrimaryTopCenter();
    }

    private void PlaceOnPrimaryTopCenter()
    {
        var display = DisplayArea.Primary ?? DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (display is null) return;
        var (widthPx, heightPx) = ComputeWindowSizePx();
        var work = display.WorkArea;
        var (x, y) = CapsuleLayoutMetrics.ResolveDefaultPosition(work.X, work.Y, work.Width, widthPx, RasterScale);
        AppWindow.MoveAndResize(new RectInt32(x, y, widthPx, heightPx));
        AssertTopmost();
        hasSavedOrPlacedPosition = true;
    }

    private (int Width, int Height) ComputeWindowSizePx()
    {
        var scale = ContentScale;
        return ((int)Math.Round(CapsuleLayoutMetrics.WindowWidthDip * scale),
            (int)Math.Round(CapsuleLayoutMetrics.WindowHeightDip * scale));
    }

    private void SizeWindowToContentScale(bool preserveCenter)
    {
        if (closed) return;
        var (widthPx, heightPx) = ComputeWindowSizePx();
        var pos = AppWindow.Position;
        var size = AppWindow.Size;
        if (size.Width == widthPx && size.Height == heightPx) return;
        var x = preserveCenter ? pos.X + (size.Width - widthPx) / 2 : pos.X;
        AppWindow.MoveAndResize(new RectInt32(x, pos.Y, widthPx, heightPx));
        AssertTopmost();
    }

    private void OnTextScaleFactorChanged(UISettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            SizeWindowToContentScale(preserveCenter: true);
            TextScaleChanged?.Invoke(TextScaleFactor);
            UpdateMousePassthrough();
        });
    }

    private void UpdateMousePassthrough()
    {
        if (closed || !GetCursorPos(out var point) || !ScreenToClient(Handle, ref point) || !GetClientRect(Handle, out var bounds))
            return;

        var scale = ContentScale;
        var inside = dragCompletion is not null || pointerRegion.AcceptsPhysical(
            point.X, point.Y,
            bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
            scale, hitWidth, expanded,
            CapsuleLayoutMetrics.WindowWidthDip, CapsuleLayoutMetrics.WindowHeightDip,
            collapsedHitHeight, expandedHitHeight);
        SetMousePassthrough(!inside);
        var leftButtonDown = (GetAsyncKeyState(1) & 0x8000) != 0;
        if (inside != lastPointerInside || (!inside && expanded))
        {
            lastPointerInside = inside;
            PointerInsideChanged?.Invoke(inside, leftButtonDown);
        }
    }

    private void SetMousePassthrough(bool ignore)
    {
        if (ignore == ignoresMouse) return;
        var exStyle = GetWindowLongPtr(Handle, -20).ToInt64();
        SetWindowLongPtr(Handle, -20, (nint)(ignore ? exStyle | PassthroughExStyle : exStyle & ~PassthroughExStyle));
        if (ignore) SetLayeredWindowAttributes(Handle, 0, 255, 2);
        ignoresMouse = ignore;
    }

    private void ApplyPopupNoActivateStyles()
    {
        var style = GetWindowLongPtr(Handle, -16).ToInt64();
        style &= ~(0x00C00000L | 0x00040000L | 0x00800000L); // strip CAPTION | THICKFRAME | BORDER
        style |= 0x80000000L; // WS_POPUP
        SetWindowLongPtr(Handle, -16, (nint)style);

        var exStyle = GetWindowLongPtr(Handle, -20).ToInt64();
        exStyle |= 0x08000080L; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
        exStyle &= ~0x00040000L; // strip WS_EX_APPWINDOW
        SetWindowLongPtr(Handle, -20, (nint)exStyle);
        SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0, TopmostFlags | 0x0020); // SWP_FRAMECHANGED
    }

    private void AssertTopmost()
    {
        if (closed || allowClose || !lifetime.Visible || assertingTopmost) return;
        assertingTopmost = true;
        try { SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0, TopmostFlags); }
        finally { assertingTopmost = false; }
    }

    private void OnForegroundChanged(nint hook, uint evt, nint hwnd, int objectId, int childId, uint thread, uint time)
    {
        if (!closed && lifetime.Visible) DispatcherQueue.TryEnqueue(AssertTopmost);
    }

    private void RemoveForegroundHook()
    {
        if (foregroundHook == 0) return;
        UnhookWinEvent(foregroundHook);
        foregroundHook = 0;
    }

    private void ConfigureDwmTransparency()
    {
        var region = CreateRectRgn(0, 0, -1, -1);
        if (region != 0)
        {
            try
            {
                var blur = new BlurBehind { Flags = 3, Enable = 1, Region = region };
                DwmEnableBlurBehindWindow(Handle, ref blur);
            }
            finally { DeleteObject(region); }
        }

        var noBorder = unchecked((int)0xFFFFFFFE);
        DwmSetWindowAttribute(Handle, 34, ref noBorder, sizeof(int));
        var noRounding = 1;
        DwmSetWindowAttribute(Handle, 33, ref noRounding, sizeof(int));
        var noTransition = 1;
        DwmSetWindowAttribute(Handle, 3, ref noTransition, sizeof(int));
    }

    private void EnsureChildrenSubclassed()
    {
        EnumChildWindows(Handle, (child, _) =>
        {
            if (!subclassedChildren.Contains(child))
            {
                if (SetWindowSubclass(child, childSubclassDelegate, ChildSubclassId, 0))
                    subclassedChildren.Add(child);
            }
            return true;
        }, 0);
    }

    private nint ParentWndProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data)
    {
        try
        {
            switch (msg)
            {
                case 0x0047 when lifetime.Visible: // WM_WINDOWPOSCHANGED
                    if ((GetWindowLongPtr(hwnd, -20).ToInt64() & WsExTopmost) == 0) AssertTopmost();
                    break;
                case 0x0021: return 3; // WM_MOUSEACTIVATE -> MA_NOACTIVATE
                case 0x024B: return 3; // WM_POINTERACTIVATE -> PA_NOACTIVATE
                case 0x0014: // WM_ERASEBKGND
                    if (GetClientRect(hwnd, out var area)) FillRect((nint)wp, ref area, GetStockObject(4));
                    return 1;
                case 0x0113 when wp == DragTimerId:
                    UpdateDrag();
                    return 0;
                case 0x001F: // WM_CANCELMODE
                    EndDrag(commitPosition: false);
                    break;
                case 0x031E: // WM_DWMCOMPOSITIONCHANGED
                    ConfigureDwmTransparency();
                    break;
                case 0x02E0: // WM_DPICHANGED
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!closed) SizeWindowToContentScale(preserveCenter: true);
                    });
                    break;
            }
        }
        catch (Exception error) { PreviewLog.Write($"capsule native message 0x{msg:X}: {error.Message}"); }
        return DefSubclassProc(hwnd, msg, wp, lp);
    }

    private nint ChildWndProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data)
    {
        if (msg is 0x0021 or 0x024B) return 3; // MA_NOACTIVATE / PA_NOACTIVATE
        return DefSubclassProc(hwnd, msg, wp, lp);
    }

    private void HandleWindowClosed()
    {
        if (closed) return;
        closed = true;
        RemoveForegroundHook();
        EndDrag(commitPosition: false);
        lifetime.Close();
        mouseTimer.Stop();
        uiSettings.TextScaleFactorChanged -= OnTextScaleFactorChanged;
        foreach (var child in subclassedChildren) RemoveWindowSubclass(child, childSubclassDelegate, ChildSubclassId);
        subclassedChildren.Clear();
        RemoveWindowSubclass(Handle, parentSubclassDelegate, ParentSubclassId);
        LiveHosts.Remove(Handle);
        Closed?.Invoke(this, EventArgs.Empty);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Win32Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Win32Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct BlurBehind { public uint Flags; public int Enable; public nint Region; public int Transition; }
    private delegate nint SubclassProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data);
    private delegate bool EnumWindowsProc(nint hwnd, nint lp);
    private delegate void WinEventProc(nint hook, uint evt, nint hwnd, int objectId, int childId, uint thread, uint time);

    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);

    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Win32Rect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Win32Rect rect);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmdShow);
    [DllImport("user32.dll", SetLastError = true)] private static extern nuint SetTimer(nint hwnd, nuint id, uint interval, nint callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint hwnd, nuint id);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Win32Point point);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref Win32Point point);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern int FillRect(nint dc, ref Win32Rect rect, nint brush);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowsProc cb, nint lp);
    [DllImport("gdi32.dll")] private static extern nint GetStockObject(int index);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("dwmapi.dll")] private static extern int DwmEnableBlurBehindWindow(nint hwnd, ref BlurBehind blur);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wp, nint lp);
}
