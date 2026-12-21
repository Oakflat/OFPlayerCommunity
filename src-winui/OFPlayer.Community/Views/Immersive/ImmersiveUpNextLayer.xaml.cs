using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Immersive;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;
using Windows.System;
using Windows.UI;

namespace OFPlayer_WinUI.Views.Immersive;

/// <summary>
/// Native immersive up-next layer: coordinates the quiet peek pill, frosted search card,
/// riding <see cref="ImmersiveShelfCat"/>, keyboard shortcuts (<c>/</c>, <c>Ctrl+F</c>, <c>Esc</c>),
/// and right-edge reserve reporting. Direct <see cref="MainViewModel"/> queries live in
/// <c>ImmersiveUpNextLayer.Data.cs</c>.
/// </summary>
public sealed partial class ImmersiveUpNextLayer : UserControl
{
    private const int UpNextLimit = 24;
    private const int SearchLimit = 50;
    private const int SearchDelayMs = 140;
    private const int TrackChangeDelayMs = 160;
    private const int ToastMs = 2400;
    private const int RowLookupConcurrency = 4;
    private const double ShareMinWidth = 640;
    private const double ReserveGap = 24;

    private static readonly Vector4 CardInEase = new(0.05f, 0.7f, 0.1f, 1f);
    private static readonly Vector4 CardOutEase = new(0.4f, 0f, 1f, 1f);
    private static readonly Vector4 CatRideEase = new(0.34f, 1.4f, 0.64f, 1f);

    private readonly SolidColorBrush transparentBrush = new(Color.FromArgb(0, 0, 0, 0));
    private readonly SolidColorBrush peekRestLabelFg = new(Color.FromArgb(184, 255, 255, 255));
    private readonly SolidColorBrush peekRestTitleFg = new(Color.FromArgb(240, 255, 255, 255));
    private readonly SolidColorBrush peekRestIconFg = new(Color.FromArgb(196, 255, 255, 255));
    private readonly SolidColorBrush peekRestCoverBg = new(Color.FromArgb(20, 255, 255, 255));
    private readonly SolidColorBrush peekLightLabelFg = new(Color.FromArgb(176, 20, 22, 26));
    private readonly SolidColorBrush peekLightTitleFg = new(Color.FromArgb(255, 18, 20, 24));
    private readonly SolidColorBrush peekLightIconFg = new(Color.FromArgb(196, 20, 22, 26));
    private readonly SolidColorBrush peekLightCoverBg = new(Color.FromArgb(20, 0, 0, 0));
    private readonly SolidColorBrush peekLightKeyBg = new(Color.FromArgb(74, 255, 255, 255));
    private readonly SolidColorBrush peekLightKeyBorder = new(Color.FromArgb(36, 0, 0, 0));
    private readonly SolidColorBrush peekLightKeyFg = new(Color.FromArgb(224, 20, 22, 26));
    private readonly SolidColorBrush peekDarkKeyBg = new(Color.FromArgb(28, 255, 255, 255));
    private readonly SolidColorBrush peekDarkKeyBorder = new(Color.FromArgb(42, 255, 255, 255));
    private readonly SolidColorBrush peekDarkKeyFg = new(Color.FromArgb(224, 242, 244, 248));
    private readonly Brush peekHoverLightBg;
    private readonly Brush peekOpenLightBg;
    private readonly Brush peekRimLight;
    private readonly Brush peekHoverDarkBg;
    private readonly Brush peekOpenDarkBg;
    private readonly Brush peekRimDark;

    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer searchTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer refreshTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer toastTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer closeTimer;
    private readonly Microsoft.UI.Composition.Visual catVisual;
    private double lastCatTranslateY = double.NaN;

    private MainViewModel? viewModel;
    private bool presentationVisible;
    private bool playing;
    private bool open;
    private bool peekHover;
    private bool available;
    private bool canEdit;
    private string? activeTrackId;
    private long? lastQueueVersion;

    private UpNextTrack[] upNextTracks = [];
    private int upNextTotal;
    private string query = string.Empty;
    private UpNextScope scope = UpNextScope.Queue;
    private UpNextTrack[] searchResults = [];
    private string resultQuery = string.Empty;
    private int resultTotal;
    private int libraryTotal;
    private bool searching;
    private int? selectedIndex;
    private string? pendingTrackId;
    private (string Text, bool Error)? toast;
    private string? peekCoverTrackId;
    private double lastReportedReserve = -1;

    private int snapshotEpoch;
    private int searchEpoch;
    private bool disposed;

    public event Action<double>? ReserveChanged;

    public bool IsOpen => open;
    public bool PanelHasFocus => open && Panel.ContainsFocus;

    public ImmersiveUpNextLayer()
    {
        InitializeComponent();
        peekHoverLightBg = (Brush)Resources["PeekGlassHoverLightBrush"];
        peekOpenLightBg = (Brush)Resources["PeekGlassOpenLightBrush"];
        peekRimLight = (Brush)Resources["PeekGlassRimLightBrush"];
        peekHoverDarkBg = (Brush)Resources["PeekGlassHoverDarkBrush"];
        peekOpenDarkBg = (Brush)Resources["PeekGlassOpenDarkBrush"];
        peekRimDark = (Brush)Resources["PeekGlassRimDarkBrush"];
        ActualThemeChanged += (_, _) => RenderPeek();
        Panel.AttachShadowReceiver(ShadowReceiver);
        PeekShadow.Receivers.Add(ShadowReceiver);
        ElementCompositionPreview.SetIsTranslationEnabled(CardHost, true);
        ElementCompositionPreview.SetIsTranslationEnabled(CatHost, true);
        catVisual = ElementCompositionPreview.GetElementVisual(CatHost);
        catVisual.CenterPoint = new Vector3(100f, 76f, 0f);

        searchTimer = DispatcherQueue.CreateTimer();
        searchTimer.IsRepeating = false;
        searchTimer.Interval = TimeSpan.FromMilliseconds(SearchDelayMs);
        searchTimer.Tick += (_, _) => _ = RunSearchAsync(searchEpoch, query.Trim(), scope);

        refreshTimer = DispatcherQueue.CreateTimer();
        refreshTimer.IsRepeating = false;
        refreshTimer.Interval = TimeSpan.FromMilliseconds(TrackChangeDelayMs);
        refreshTimer.Tick += (_, _) => _ = RefreshAsync();

        toastTimer = DispatcherQueue.CreateTimer();
        toastTimer.IsRepeating = false;
        toastTimer.Interval = TimeSpan.FromMilliseconds(ToastMs);
        toastTimer.Tick += (_, _) => { toast = null; RenderPanel(); };

        closeTimer = DispatcherQueue.CreateTimer();
        closeTimer.IsRepeating = false;
        closeTimer.Interval = TimeSpan.FromMilliseconds(180);
        closeTimer.Tick += (_, _) => FinishClose();

        Panel.QueryChanged += OnQueryChanged;
        Panel.ScopeChanged += OnScopeChanged;
        Panel.PlayRequested += track => _ = RunTrackActionAsync(track, id => viewModel!.PlayUpNextTrackAsync(id), "upNext.playing", "upNext.unavailable");
        Panel.QueueNextRequested += track => _ = RunTrackActionAsync(track, id => viewModel!.QueueUpNextTrackAsync(id), "upNext.queued", "upNext.unavailable");
        Panel.SelectionMoved += OnSelectionMoved;
        Panel.RowHovered += idx => { selectedIndex = idx; Panel.UpdateSelection(selectedIndex, scrollIntoView: false); };
        Panel.CloseRequested += () => ClosePanel(animate: true);
        ShelfCat.Pressed += () => { if (!open) OpenPanel(); };

        Unloaded += (_, _) => DisposeTimers();
    }

    public void AttachViewModel(MainViewModel? vm) => viewModel = vm;

    public void SetPresentationState(bool visible, string? trackId, bool isPlaying)
    {
        var becameVisible = visible && !presentationVisible;
        var trackChanged = !string.Equals(activeTrackId, trackId, StringComparison.Ordinal);
        presentationVisible = visible;
        activeTrackId = trackId;
        playing = isPlaying;

        if (!visible)
        {
            ClosePanel(animate: false);
            UpdateCatVisual();
            return;
        }

        if (becameVisible) _ = RefreshAsync();
        else if (trackChanged) ScheduleRefresh();
        if (open) RenderPanel();
        UpdateCatVisual();
    }

    public void TrimIdleResources()
    {
        if (open) return;
        Panel.TrimIdleRows();
        peekCoverTrackId = null;
        PeekCoverImage.Source = null;
        PeekCoverImage.Visibility = Visibility.Collapsed;
    }

    public void NotifyQueueVersion(long? queueVersion)
    {
        if (queueVersion is not { } version || version == lastQueueVersion) return;
        lastQueueVersion = version;
        if (!presentationVisible) return;
        ScheduleRefresh();
        var trimmed = query.Trim();
        if (trimmed.Length > 0 && scope == UpNextScope.Queue)
        {
            searchTimer.Stop();
            searchEpoch++;
            searchTimer.Start();
        }
    }

    public void ApplyLocalization()
    {
        Panel.ApplyLocalization();
        RenderPeek();
        if (open) RenderPanel();
        UpdateCatVisual();
    }

    public bool TryHandleEscape()
    {
        if (!presentationVisible || !open) return false;
        if (!string.IsNullOrEmpty(query))
        {
            Panel.ClearQueryAndFocus();
            return true;
        }
        ClosePanel(animate: true);
        return true;
    }

    public bool TryHandleShortcut(VirtualKey key, bool ctrlDown, bool altDown, bool shiftDown)
    {
        if (!presentationVisible || !available) return false;
        if (open && key == VirtualKey.Escape)
        {
            if (Panel.ContainsFocus && !string.IsNullOrEmpty(query)) return false;
            ClosePanel(animate: true);
            return true;
        }
        if (altDown || shiftDown) return false;
        var isSearch = (ctrlDown && key == VirtualKey.F) || (!ctrlDown && (int)key == 191);
        if (!isSearch || Panel.ContainsFocus) return false;
        if (open) Panel.FocusInput();
        else OpenPanel();
        return true;
    }

    public void OpenPanel()
    {
        if (!available || open) return;
        closeTimer.Stop();
        open = true;
        DismissCatcher.Visibility = Visibility.Visible;
        CardHost.Visibility = Visibility.Visible;
        UpdateLayoutMetrics(animateCat: true);
        RenderPeek();
        RenderPanel();
        AnimateCardIn();
        UpdateCatVisual();
        ReportReserve();
        if (upNextTracks.Length == 0) _ = RefreshAsync();
        DispatcherQueue.TryEnqueue(() => Panel.FocusInput());
    }

    public void ClosePanel(bool animate)
    {
        if (!open) return;
        var hadFocus = Panel.ContainsFocus;
        open = false;
        DismissCatcher.Visibility = Visibility.Collapsed;
        RenderPeek();
        UpdateCatVisual();
        UpdateLayoutMetrics(animateCat: animate);
        ReportReserve();

        closeTimer.Stop();
        if (animate && Motion.Enabled)
        {
            AnimateCardOut();
            closeTimer.Start();
        }
        else
        {
            FinishClose();
        }

        if (hadFocus) PeekButton.Focus(FocusState.Programmatic);
    }

    private void FinishClose()
    {
        if (open) return;
        CardHost.Visibility = Visibility.Collapsed;
        query = string.Empty;
        scope = UpNextScope.Queue;
        selectedIndex = null;
        searchResults = [];
        resultQuery = string.Empty;
        resultTotal = 0;
        libraryTotal = 0;
        searching = false;
        Panel.SetQueryText(string.Empty);
    }

    private void RenderPeek()
    {
        var next = upNextTracks.Length > 0 ? upNextTracks[0] : null;
        PeekLabelText.Text = next is not null
            ? Localization.Format("upNext.label", ("count", upNextTotal.ToString()))
            : Localization.Get("upNext.searchHint");

        if (next is not null)
        {
            PeekTitleText.Text = string.IsNullOrWhiteSpace(next.Artist) ? next.Title : $"{next.Title} · {next.Artist}";
            PeekTitleText.Visibility = Visibility.Visible;
            PeekFallbackIcon.Glyph = "\uE8D6";
            if (!string.Equals(peekCoverTrackId, next.Id, StringComparison.Ordinal))
            {
                peekCoverTrackId = next.Id;
                _ = LoadPeekCoverAsync(next.Id);
            }
        }
        else
        {
            peekCoverTrackId = null;
            PeekCoverImage.Source = null;
            PeekCoverImage.Visibility = Visibility.Collapsed;
            PeekTitleText.Visibility = Visibility.Collapsed;
            PeekFallbackIcon.Glyph = "\uE721";
        }

        var tip = Localization.Get(open ? "upNext.collapse" : "upNext.open");
        ToolTipService.SetToolTip(PeekButton, tip);
        AutomationProperties.SetName(PeekButton, open
            ? tip
            : next is not null ? Localization.Format("upNext.openWith", ("title", next.Title)) : tip);

        PeekChevron.Glyph = open ? "\uE70D" : "\uE70E";
        PeekKeyHint.Visibility = !open && peekHover && ActualWidth > 960 ? Visibility.Visible : Visibility.Collapsed;
        var lit = open || peekHover;
        var dark = ActualTheme == ElementTheme.Dark;
        var lightSurface = lit && !dark;
        PeekSurface.Opacity = lit ? 1.0 : 0.90;
        PeekSurface.Background = open ? (dark ? peekOpenDarkBg : peekOpenLightBg)
            : peekHover ? (dark ? peekHoverDarkBg : peekHoverLightBg)
            : transparentBrush;
        PeekSurface.BorderBrush = lit ? (dark ? peekRimDark : peekRimLight) : transparentBrush;
        PeekSurface.Translation = lit ? new Vector3(0f, 0f, 16f) : Vector3.Zero;
        PeekLabelText.Foreground = lightSurface ? peekLightLabelFg : peekRestLabelFg;
        PeekTitleText.Foreground = lightSurface ? peekLightTitleFg : peekRestTitleFg;
        PeekChevron.Foreground = lightSurface ? peekLightIconFg : peekRestIconFg;
        PeekFallbackIcon.Foreground = lightSurface ? peekLightIconFg : peekRestIconFg;
        PeekCoverHost.Background = lightSurface ? peekLightCoverBg : peekRestCoverBg;
        PeekKeyHint.Background = dark ? peekDarkKeyBg : peekLightKeyBg;
        PeekKeyHint.BorderBrush = dark ? peekDarkKeyBorder : peekLightKeyBorder;
        PeekKeyHintText.Foreground = dark ? peekDarkKeyFg : peekLightKeyFg;
    }

    private void RenderPanel()
    {
        var rows = CurrentRows();
        selectedIndex = ImmersiveUpNextSearch.SettleSelection(selectedIndex, rows.Length, query.Trim().Length > 0);
        Panel.Render(
            rows, query.Trim(), resultQuery, scope,
            upNextTotal, resultTotal, libraryTotal, searching,
            selectedIndex, activeTrackId, playing, canEdit, pendingTrackId, toast, viewModel ?? MainViewModel.Active);
    }

    private void UpdateCatVisual()
    {
        var mood = peekHover ? ShelfCatMood.Curious : playing ? ShelfCatMood.Awake : ShelfCatMood.Sleep;
        var label = Localization.Get(open ? "upNext.pet" : "upNext.open");
        ShelfCat.SetState(mood, label, isStill: !presentationVisible || !Motion.Enabled);
    }

    private void OnLayerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateLayoutMetrics(animateCat: false);
        RenderPeek();
        if (open) ReportReserve();
    }

    private void UpdateLayoutMetrics(bool animateCat)
    {
        var w = ActualWidth > 0 ? ActualWidth : 1280;
        var h = ActualHeight > 0 ? ActualHeight : 800;
        var z = w >= 1880 && h >= 1040 ? 1.12
            : (w <= 960 || h <= 640) ? 0.82
            : (w <= 1180 || h <= 760) ? 0.90
            : 1.0;

        var right = w * 0.08;
        const double peekBottom = 132;
        var shortWindow = h <= 620;
        var cardBottom = shortWindow ? peekBottom : peekBottom + 60 * z;
        var topRoom = shortWindow ? 80.0 : 120.0;
        var cardWidth = Math.Min(360 * z, Math.Max(220, w - 32));
        var cardHeight = Math.Clamp(h - cardBottom - topRoom, 180 * z, 400 * z);

        PeekButton.Margin = new Thickness(0, 0, right, peekBottom);
        PeekButton.MaxWidth = Math.Min(340 * z, w * 0.28);
        PeekTextStack.Visibility = w <= 760 ? Visibility.Collapsed : Visibility.Visible;

        CardHost.Width = cardWidth;
        CardHost.Height = cardHeight;
        CardHost.Margin = new Thickness(0, 0, right, cardBottom);

        CatHost.Visibility = w <= 760 || (shortWindow && open) ? Visibility.Collapsed : Visibility.Visible;
        CatHost.Margin = new Thickness(0, 0, Math.Max(4, right - 12 * z), peekBottom + 22 * z);
        catVisual.Scale = new Vector3((float)z, (float)z, 1f);

        var catClosedBottom = peekBottom + 22 * z;
        var catOpenBottom = cardBottom + cardHeight - 26 * z;
        var targetCatTranslateY = open ? -(catOpenBottom - catClosedBottom) : 0;
        if (double.IsNaN(lastCatTranslateY) || Math.Abs(targetCatTranslateY - lastCatTranslateY) >= 0.5)
        {
            lastCatTranslateY = targetCatTranslateY;
            if (animateCat && Motion.Enabled)
            {
                var c = catVisual.Compositor;
                var anim = c.CreateVector3KeyFrameAnimation();
                anim.InsertKeyFrame(1f, new Vector3(0f, (float)targetCatTranslateY, 0f), Motion.Ease(c, CatRideEase));
                anim.Duration = TimeSpan.FromMilliseconds(560);
                catVisual.StartAnimation("Translation", anim);
            }
            else
            {
                catVisual.StopAnimation("Translation");
                catVisual.Properties.InsertVector3("Translation", new Vector3(0f, (float)targetCatTranslateY, 0f));
            }
        }
    }

    private void ReportReserve()
    {
        var w = ActualWidth;
        var pixels = open && w >= ShareMinWidth ? Math.Ceiling(w * 0.08 + CardHost.Width + ReserveGap) : 0;
        if (Math.Abs(pixels - lastReportedReserve) < 0.5) return;
        lastReportedReserve = pixels;
        ReserveChanged?.Invoke(pixels);
    }

    private void AnimateCardIn()
    {
        var visual = ElementCompositionPreview.GetElementVisual(CardHost);
        visual.Scale = Vector3.One;
        if (!Motion.Enabled)
        {
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }
        var c = visual.Compositor;
        var ease = Motion.Ease(c, CardInEase);
        var dur = TimeSpan.FromMilliseconds(280);

        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 0f);
        op.InsertKeyFrame(1f, 1f, ease);
        op.Duration = dur;

        var tr = c.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(0f, new Vector3(0f, 14f, 0f));
        tr.InsertKeyFrame(1f, Vector3.Zero, ease);
        tr.Duration = dur;

        visual.StartAnimation("Opacity", op);
        visual.StartAnimation("Translation", tr);
    }

    private void AnimateCardOut()
    {
        var visual = ElementCompositionPreview.GetElementVisual(CardHost);
        var c = visual.Compositor;
        var ease = Motion.Ease(c, CardOutEase);
        var dur = TimeSpan.FromMilliseconds(170);

        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(1f, 0f, ease);
        op.Duration = dur;

        var tr = c.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(1f, new Vector3(0f, 8f, 0f), ease);
        tr.Duration = dur;

        visual.StartAnimation("Opacity", op);
        visual.StartAnimation("Translation", tr);
    }

    private void OnPeekClicked(object sender, RoutedEventArgs e) { if (open) ClosePanel(animate: true); else OpenPanel(); }
    private void OnPeekPointerEntered(object sender, PointerRoutedEventArgs e) { peekHover = true; RenderPeek(); UpdateCatVisual(); }
    private void OnPeekPointerExited(object sender, PointerRoutedEventArgs e) { peekHover = false; RenderPeek(); UpdateCatVisual(); }
    private void OnDismissCatcherPressed(object sender, PointerRoutedEventArgs e) { ClosePanel(animate: true); e.Handled = true; }

    private void DisposeTimers()
    {
        disposed = true;
        searchTimer.Stop();
        refreshTimer.Stop();
        toastTimer.Stop();
        closeTimer.Stop();
        catVisual.StopAnimation("Translation");
    }
}
