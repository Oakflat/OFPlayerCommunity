using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Immersive;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace OFPlayer_WinUI.Views.Immersive;

internal enum UpNextScope { Queue, Library }

/// <summary>
/// Virtualized Acrylic UpNext search &amp; queue card for the native immersive player.
/// Uses <see cref="ItemsRepeater"/> with element recycling (only visible ~7 rows realized),
/// structural diff guards, O(1) hover/selection updates, and async generation-fenced covers.
/// </summary>
public sealed partial class ImmersiveUpNextPanel : UserControl
{
    private readonly SolidColorBrush transparentBrush = new(Color.FromArgb(0, 0, 0, 0));
    private readonly SolidColorBrush fieldBgNormal = new(Color.FromArgb(56, 255, 255, 255));
    private readonly SolidColorBrush fieldBgFocus = new(Color.FromArgb(96, 255, 255, 255));
    private readonly SolidColorBrush fieldBorderNormal = new(Color.FromArgb(34, 0, 0, 0));
    private readonly SolidColorBrush fieldBorderFocus = new(Color.FromArgb(72, 0, 0, 0));
    private readonly SolidColorBrush scopeOnBg = new(Color.FromArgb(164, 255, 255, 255));
    private readonly SolidColorBrush scopeOnFg = new(Color.FromArgb(255, 18, 20, 24));
    private readonly SolidColorBrush scopeOffFg = new(Color.FromArgb(166, 20, 22, 26));
    private readonly SolidColorBrush rowHoverBg = new(Color.FromArgb(18, 0, 0, 0));
    private readonly SolidColorBrush rowSelectedBg = new(Color.FromArgb(28, 0, 0, 0));
    private readonly SolidColorBrush rowSelectedBorder = new(Color.FromArgb(32, 0, 0, 0));
    private readonly SolidColorBrush accentBrush = new(Color.FromArgb(255, 0, 95, 184));
    private readonly SolidColorBrush titleBrush = new(Color.FromArgb(255, 18, 20, 24));
    private readonly SolidColorBrush metaBrush = new(Color.FromArgb(176, 20, 22, 26));
    private readonly SolidColorBrush matchBrush = new(Color.FromArgb(255, 0, 95, 184));
    private readonly SolidColorBrush coverOverlayBg = new(Color.FromArgb(115, 0, 0, 0));
    private readonly SolidColorBrush coverGlyphBrush = new(Color.FromArgb(180, 255, 255, 255));
    private readonly SolidColorBrush playOverlayFg = new(Color.FromArgb(255, 255, 255, 255));
    private readonly SolidColorBrush toastNormalFg = new(Color.FromArgb(255, 18, 20, 24));
    private readonly SolidColorBrush toastErrorFg = new(Color.FromArgb(255, 180, 35, 24));

    private sealed class RowSlot
    {
        public required Border Root { get; init; }
        public required Border CoverCell { get; init; }
        public required Image CoverImage { get; init; }
        public required Grid EqOverlay { get; init; }
        public required Border[] EqBars { get; init; }
        public required Grid PlayOverlay { get; init; }
        public required TextBlock TitleBlock { get; init; }
        public required TextBlock MetaBlock { get; init; }
        public required Button QueueNextButton { get; init; }
        public required TextBlock DurationBlock { get; init; }
        public UpNextTrack? Track;
        public int Index = -1;
        public bool IsCurrent;
        public bool Hovered;
        public bool CanEditRow;
        public bool HasDuration;
        public string? BoundCoverTrackId;
        public int CoverGeneration;
        public string? LastTitleKey;
        public string? LastMetaKey;
    }

    private sealed class RowElementFactory(ImmersiveUpNextPanel owner) : IElementFactory
    {
        private readonly Stack<Border> pool = new();

        public UIElement GetElement(ElementFactoryGetArgs args) =>
            pool.Count > 0 ? pool.Pop() : owner.CreateRowTemplate();

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is Border border) pool.Push(border);
        }
    }

    private readonly HashSet<RowSlot> realizedSlots = new();
    private IReadOnlyList<UpNextTrack> boundRows = Array.Empty<UpNextTrack>();
    private string boundHighlightQuery = string.Empty;
    private MainViewModel? boundViewModel;
    private bool suppressTextEvent;
    private UpNextScope scope = UpNextScope.Queue;
    private int? selectedIndex;
    private string? pendingTrackId;
    private string? activeTrackId;
    private bool playing;
    private bool canEdit;

    public event Action<string>? QueryChanged;
    internal event Action<UpNextScope>? ScopeChanged;
    public event Action<UpNextTrack>? PlayRequested;
    public event Action<UpNextTrack>? QueueNextRequested;
    public event Action<int>? SelectionMoved;
    public event Action<int>? RowHovered;
    public event Action? CloseRequested;

    public ImmersiveUpNextPanel()
    {
        InitializeComponent();
        RowsRepeater.ItemTemplate = new RowElementFactory(this);
        ActualThemeChanged += (_, _) => ApplyThemePalette();
        ApplyThemePalette();
        ApplyLocalization();
    }

    private void ApplyThemePalette()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        fieldBgNormal.Color = dark ? Color.FromArgb(20, 255, 255, 255) : Color.FromArgb(56, 255, 255, 255);
        fieldBgFocus.Color = dark ? Color.FromArgb(34, 255, 255, 255) : Color.FromArgb(96, 255, 255, 255);
        fieldBorderNormal.Color = dark ? Color.FromArgb(36, 255, 255, 255) : Color.FromArgb(34, 0, 0, 0);
        fieldBorderFocus.Color = dark ? Color.FromArgb(72, 255, 255, 255) : Color.FromArgb(72, 0, 0, 0);
        scopeOnBg.Color = dark ? Color.FromArgb(40, 255, 255, 255) : Color.FromArgb(164, 255, 255, 255);
        scopeOnFg.Color = dark ? Color.FromArgb(255, 242, 244, 248) : Color.FromArgb(255, 18, 20, 24);
        scopeOffFg.Color = dark ? Color.FromArgb(166, 237, 240, 247) : Color.FromArgb(166, 20, 22, 26);
        rowHoverBg.Color = dark ? Color.FromArgb(20, 255, 255, 255) : Color.FromArgb(18, 0, 0, 0);
        rowSelectedBg.Color = dark ? Color.FromArgb(34, 255, 255, 255) : Color.FromArgb(28, 0, 0, 0);
        rowSelectedBorder.Color = dark ? Color.FromArgb(38, 255, 255, 255) : Color.FromArgb(32, 0, 0, 0);
        accentBrush.Color = dark ? Color.FromArgb(255, 96, 205, 255) : Color.FromArgb(255, 0, 95, 184);
        titleBrush.Color = dark ? Color.FromArgb(255, 242, 244, 248) : Color.FromArgb(255, 18, 20, 24);
        metaBrush.Color = dark ? Color.FromArgb(176, 237, 240, 247) : Color.FromArgb(176, 20, 22, 26);
        matchBrush.Color = accentBrush.Color;
        toastNormalFg.Color = titleBrush.Color;
        toastErrorFg.Color = dark ? Color.FromArgb(255, 255, 153, 164) : Color.FromArgb(255, 180, 35, 24);

        var focused = SearchBox.FocusState != FocusState.Unfocused;
        SearchFieldBorder.Background = focused ? fieldBgFocus : fieldBgNormal;
        SearchFieldBorder.BorderBrush = focused ? fieldBorderFocus : fieldBorderNormal;
        var inQueue = scope == UpNextScope.Queue;
        ScopeQueueButton.Background = inQueue ? scopeOnBg : transparentBrush;
        ScopeQueueButton.Foreground = inQueue ? scopeOnFg : scopeOffFg;
        ScopeLibraryButton.Background = !inQueue ? scopeOnBg : transparentBrush;
        ScopeLibraryButton.Foreground = !inQueue ? scopeOnFg : scopeOffFg;
        foreach (var slot in realizedSlots)
            if (slot.Index >= 0 && slot.Index < boundRows.Count) ApplyRowVisualState(slot, selectedIndex == slot.Index);
    }

    public bool ContainsFocus => SearchBox.FocusState != FocusState.Unfocused ||
        FocusManager.GetFocusedElement(XamlRoot) is DependencyObject el && IsDescendant(el);

    public void FocusInput()
    {
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectAll();
    }

    public void SetQueryText(string text)
    {
        if (SearchBox.Text == text) return;
        suppressTextEvent = true;
        try { SearchBox.Text = text; }
        finally { suppressTextEvent = false; }
        UpdateSearchDecorations(text);
    }

    public void ApplyLocalization()
    {
        AutomationProperties.SetName(CardSurface, Localization.Get("upNext.heading"));
        var placeholder = Localization.Get("upNext.placeholder");
        AutomationProperties.SetName(SearchBox, placeholder);
        SearchBox.PlaceholderText = placeholder;
        AutomationProperties.SetName(ClearButton, Localization.Get("upNext.clear"));
        ToolTipService.SetToolTip(ClearButton, Localization.Get("upNext.clear"));
        ScopeQueueButton.Content = Localization.Get("upNext.scopeQueue");
        ScopeLibraryButton.Content = Localization.Get("upNext.scopeLibrary");
        EmptyWidenButton.Content = Localization.Get("upNext.viewInLibrary");
        HintPlayText.Text = Localization.Get("player.play");
        HintPlayNextText.Text = Localization.Get("queue.next");
        HintCloseText.Text = Localization.Get("upNext.collapseShort");

        var nextLabel = Localization.Get("queue.next");
        var nextTip = Localization.Get("upNext.playNextTip");
        foreach (var slot in realizedSlots)
        {
            AutomationProperties.SetName(slot.QueueNextButton, nextLabel);
            ToolTipService.SetToolTip(slot.QueueNextButton, nextTip);
        }
    }

    internal void Render(
        IReadOnlyList<UpNextTrack> rows,
        string trimmedQuery,
        string resultQuery,
        UpNextScope currentScope,
        int upNextTotal,
        int resultTotal,
        int libraryTotal,
        bool searching,
        int? selected,
        string? currentTrackId,
        bool isPlaying,
        bool canEditQueue,
        string? busyTrackId,
        (string Text, bool Error)? toast,
        MainViewModel? viewModel)
    {
        var previousSelected = selectedIndex;
        var listChanged = !SameTrackList(boundRows, rows);
        var styleChanged = !string.Equals(boundHighlightQuery, resultQuery, StringComparison.Ordinal)
            || !string.Equals(activeTrackId, currentTrackId, StringComparison.Ordinal)
            || playing != isPlaying
            || canEdit != canEditQueue
            || !string.Equals(pendingTrackId, busyTrackId, StringComparison.Ordinal);

        scope = currentScope;
        selectedIndex = selected;
        activeTrackId = currentTrackId;
        playing = isPlaying;
        canEdit = canEditQueue;
        pendingTrackId = busyTrackId;
        boundHighlightQuery = resultQuery;
        boundViewModel = viewModel;

        var inQueue = currentScope == UpNextScope.Queue;
        var hasQuery = trimmedQuery.Length > 0;
        var canWiden = inQueue && libraryTotal > resultTotal;

        ScopeQueueButton.Background = inQueue ? scopeOnBg : transparentBrush;
        ScopeQueueButton.Foreground = inQueue ? scopeOnFg : scopeOffFg;
        ScopeLibraryButton.Background = !inQueue ? scopeOnBg : transparentBrush;
        ScopeLibraryButton.Foreground = !inQueue ? scopeOnFg : scopeOffFg;

        HeadingText.Text = !hasQuery
            ? Localization.Get(inQueue ? "upNext.heading" : "upNext.scopeLibrary")
            : Localization.Get(inQueue ? "upNext.queueResults" : "upNext.libraryResults");
        HeadingAsideText.Text = hasQuery
            ? (searching ? Localization.Get("upNext.searching") : Localization.Format("upNext.count", ("count", resultTotal.ToString())))
            : (inQueue ? Localization.Format("upNext.count", ("count", upNextTotal.ToString())) : string.Empty);

        if (listChanged)
        {
            boundRows = rows;
            RowsRepeater.ItemsSource = rows;
        }
        else if (styleChanged)
        {
            foreach (var slot in realizedSlots)
                if (slot.Index >= 0 && slot.Index < boundRows.Count) BindRowSlot(slot, boundRows[slot.Index], slot.Index);
        }
        else if (previousSelected != selectedIndex)
        {
            RefreshSelectionForIndex(previousSelected);
            RefreshSelectionForIndex(selectedIndex);
        }

        WidenButton.Visibility = hasQuery && canWiden && rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (WidenButton.Visibility == Visibility.Visible)
            WidenText.Text = Localization.Format("upNext.more", ("count", libraryTotal.ToString()));

        var showEmpty = hasQuery && !searching && rows.Count == 0;
        EmptyStatePanel.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (showEmpty)
        {
            EmptyTitleText.Text = Localization.Format(canWiden ? "upNext.noMatchQueue" : "upNext.noMatch", ("query", trimmedQuery));
            EmptyBodyText.Text = canWiden
                ? Localization.Format("upNext.libraryFound", ("count", libraryTotal.ToString()))
                : Localization.Get("upNext.noMatchBody");
            EmptyWidenButton.Visibility = canWiden ? Visibility.Visible : Visibility.Collapsed;
        }

        if (!hasQuery && inQueue && rows.Count == 0)
        {
            IdleNoteText.Text = Localization.Get("upNext.queueEmpty");
            IdleNoteText.Visibility = Visibility.Visible;
        }
        else if (!hasQuery && !inQueue)
        {
            IdleNoteText.Text = Localization.Get("upNext.libraryIdle");
            IdleNoteText.Visibility = Visibility.Visible;
        }
        else
        {
            IdleNoteText.Visibility = Visibility.Collapsed;
        }

        HintPlayNextGroup.Visibility = canEditQueue ? Visibility.Visible : Visibility.Collapsed;
        if (toast is { } msg)
        {
            ToastPanel.Visibility = Visibility.Visible;
            HintsPanel.Visibility = Visibility.Collapsed;
            ToastIcon.Visibility = msg.Error ? Visibility.Collapsed : Visibility.Visible;
            ToastText.Text = msg.Text;
            ToastText.Foreground = msg.Error ? toastErrorFg : toastNormalFg;
        }
        else
        {
            ToastPanel.Visibility = Visibility.Collapsed;
            HintsPanel.Visibility = Visibility.Visible;
        }
    }

    public void AttachShadowReceiver(UIElement receiver)
    {
        if (!CardShadow.Receivers.Contains(receiver))
            CardShadow.Receivers.Add(receiver);
    }

    public void TrimIdleRows()
    {
        boundRows = Array.Empty<UpNextTrack>();
        RowsRepeater.ItemsSource = null;
    }

    public void UpdateSelection(int? nextSelected, bool scrollIntoView)
    {
        var prev = selectedIndex;
        selectedIndex = nextSelected;
        RefreshSelectionForIndex(prev);
        RefreshSelectionForIndex(nextSelected);

        if (scrollIntoView && nextSelected is { } idx && idx >= 0 && idx < boundRows.Count)
            RowsRepeater.GetOrCreateElement(idx).StartBringIntoView();
    }

    private void RefreshSelectionForIndex(int? idx)
    {
        if (idx is not { } i || i < 0 || i >= boundRows.Count) return;
        if (RowsRepeater.TryGetElement(i) is Border { Tag: RowSlot slot })
            ApplyRowVisualState(slot, selectedIndex == i);
    }

    private static bool SameTrackList(IReadOnlyList<UpNextTrack> a, IReadOnlyList<UpNextTrack> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private void OnSearchBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        var text = SearchBox.Text ?? string.Empty;
        UpdateSearchDecorations(text);
        if (!suppressTextEvent) QueryChanged?.Invoke(text);
    }

    private void UpdateSearchDecorations(string text)
    {
        ClearButton.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSearchBoxGotFocus(object sender, RoutedEventArgs e) { SearchFieldBorder.Background = fieldBgFocus; SearchFieldBorder.BorderBrush = fieldBorderFocus; }
    private void OnSearchBoxLostFocus(object sender, RoutedEventArgs e) { SearchFieldBorder.Background = fieldBgNormal; SearchFieldBorder.BorderBrush = fieldBorderNormal; }

    public void ClearQueryAndFocus()
    {
        SetQueryText(string.Empty);
        QueryChanged?.Invoke(string.Empty);
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void OnClearClicked(object sender, RoutedEventArgs e) => ClearQueryAndFocus();
    private void OnScopeQueueClicked(object sender, RoutedEventArgs e) { ScopeChanged?.Invoke(UpNextScope.Queue); SearchBox.Focus(FocusState.Programmatic); }
    private void OnScopeLibraryClicked(object sender, RoutedEventArgs e) { ScopeChanged?.Invoke(UpNextScope.Library); SearchBox.Focus(FocusState.Programmatic); }
    private void OnWidenClicked(object sender, RoutedEventArgs e) { ScopeChanged?.Invoke(UpNextScope.Library); SearchBox.Focus(FocusState.Programmatic); }

    private void OnPanelPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Down) { e.Handled = true; SelectionMoved?.Invoke(1); }
        else if (e.Key == VirtualKey.Up) { e.Handled = true; SelectionMoved?.Invoke(-1); }
        else if (e.Key == VirtualKey.Enter && SearchBox.FocusState != FocusState.Unfocused)
        {
            e.Handled = true;
            if (boundRows.Count == 0) return;
            var idx = selectedIndex ?? 0;
            if (idx < 0 || idx >= boundRows.Count) idx = 0;
            var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            var track = boundRows[idx];
            if (ctrl && canEdit) QueueNextRequested?.Invoke(track);
            else PlayRequested?.Invoke(track);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(SearchBox.Text)) ClearQueryAndFocus();
            else CloseRequested?.Invoke();
        }
        else if (e.Key is VirtualKey.Space or VirtualKey.Left or VirtualKey.Right)
        {
            if (SearchBox.FocusState == FocusState.Unfocused) e.Handled = true;
        }
    }

    private bool IsDescendant(DependencyObject element)
    {
        for (var cur = element; cur is not null; cur = VisualTreeHelper.GetParent(cur))
            if (ReferenceEquals(cur, this)) return true;
        return false;
    }
}
