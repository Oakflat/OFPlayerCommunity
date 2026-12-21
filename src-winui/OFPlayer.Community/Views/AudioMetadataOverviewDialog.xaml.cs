using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OFPlayer.WinUI.Core.Catalog;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;

namespace OFPlayer_WinUI.Views;

/// <summary>One local dialog session. Rendering never reads the native catalog.</summary>
public sealed partial class AudioMetadataOverviewDialog : ContentDialog
{
    private const string Prefix = "library.audioMetadataOverview.";
    private readonly MainViewModel model;
    private StoredAudioMetadataOverview? renderedSnapshot;
    private string? renderedLanguage;
    private XamlRoot? observedRoot;
    private bool opened;
    private bool started;
    private bool ownsSession;
    private int retired;

    public AudioMetadataOverviewDialog(MainViewModel model)
    {
        this.model = model;
        InitializeComponent();
        ApplyStrings();
        Opened += OnOpened;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private async void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        if (Volatile.Read(ref retired) != 0) { Hide(); return; }
        opened = true;
        observedRoot = XamlRoot;
        if (observedRoot is not null) observedRoot.Changed += OnRootChanged;
        model.PropertyChanged += OnModelChanged;
        model.NavigationChanged += QueueRender;
        Localization.LanguageChanged += QueueRender;
        try
        {
            // Open may notify before its first await. Do not interpret its initial
            // owner observation as a dismissed dialog before the session starts.
            ownsSession = true;
            var pending = model.OpenAudioMetadataOverviewAsync();
            started = true;
            Render();
            await pending;
            QueueRender();
        }
        catch (Exception error)
        {
            PreviewLog.Write($"stored metadata dialog deferred: {error.GetType().Name}");
            Dismiss();
        }
    }

    private void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args) => Retire();

    private void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        opened = false;
        Retire();
    }

    private void Retire()
    {
        if (Interlocked.Exchange(ref retired, 1) != 0) return;
        model.PropertyChanged -= OnModelChanged;
        model.NavigationChanged -= QueueRender;
        Localization.LanguageChanged -= QueueRender;
        if (observedRoot is not null) observedRoot.Changed -= OnRootChanged;
        observedRoot = null;
        // Retire synchronously, before ShowAsync completion or a dispatcher post.
        if (ownsSession)
        {
            ownsSession = false;
            model.CloseAudioMetadataOverview();
        }
    }

    /// <summary>Also used when the settings page hides/unloads or ShowAsync fails.</summary>
    public void Dismiss()
    {
        Retire();
        void HideIfOpen() { if (opened) Hide(); }
        if (DispatcherQueue.HasThreadAccess) HideIfOpen();
        else DispatcherQueue.TryEnqueue(HideIfOpen);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainViewModel.AudioMetadataOverviewAvailable)
            or nameof(MainViewModel.AudioMetadataOverviewState) or nameof(MainViewModel.AudioMetadataOverview)) QueueRender();
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => QueueRender();

    private void QueueRender()
    {
        if (!opened || !started || Volatile.Read(ref retired) != 0) return;
        if (DispatcherQueue.HasThreadAccess) Render();
        else DispatcherQueue.TryEnqueue(() =>
        {
            // Read current state here, never a snapshot captured by an older post.
            if (opened && started && Volatile.Read(ref retired) == 0) Render();
        });
    }

    private void ApplyStrings()
    {
        Title = Localization.Get(Prefix + "title");
        CloseButtonText = Localization.Get("common.close");
        NoteText.Text = Localization.Get(Prefix + "note");
        FormatsTitle.Text = Localization.Get(Prefix + "formats");
        SampleRatesTitle.Text = Localization.Get(Prefix + "sampleRates");
        BitDepthsTitle.Text = Localization.Get(Prefix + "bitDepths");
        RefreshButton.Content = Localization.Get("common.refresh");
        AutomationProperties.SetName(FormatRows, FormatsTitle.Text);
        AutomationProperties.SetName(SampleRateRows, SampleRatesTitle.Text);
        AutomationProperties.SetName(BitDepthRows, BitDepthsTitle.Text);
        AutomationProperties.SetName(BusyIndicator, Localization.Get(Prefix + "loading"));
    }

    private void Render()
    {
        if (!opened || !started || Volatile.Read(ref retired) != 0) return;
        var state = model.AudioMetadataOverviewState;
        if (state == "inactive") { Dismiss(); return; }
        var snapshot = model.AudioMetadataOverview;
        if (Volatile.Read(ref retired) != 0) return;
        ApplyStrings();
        if (XamlRoot is { } root)
        {
            Scroller.Width = Math.Max(120, Math.Min(620, root.Size.Width - 96));
            Scroller.MaxHeight = Math.Max(100, root.Size.Height - 220);
        }
        var libraryId = snapshot?.LibraryId ?? model.ActiveLibraryId;
        var library = model.Libraries.FirstOrDefault(item => item.Id == libraryId);
        var label = library is null ? libraryId : MainViewModel.LibraryDisplayName(library);
        ScopeText.Text = Localization.Format(Prefix + "library", ("library", label));
        var ready = state == "ready" && snapshot is not null;
        Results.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        BusyIndicator.Visibility = state == "loading" ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = model.AudioMetadataOverviewAvailable && state != "loading";
        Notice.IsOpen = !ready || snapshot!.TotalTrackCount == 0;
        Notice.Severity = state == "error" ? InfoBarSeverity.Error
            : state == "unavailable" ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
        Notice.Message = Localization.Get(Prefix + (ready ? "empty" : state));
        if (!ready)
        {
            renderedSnapshot = null;
            FormatRows.Children.Clear();
            SampleRateRows.Children.Clear();
            BitDepthRows.Children.Clear();
            TotalText.Text = string.Empty;
            return;
        }
        TotalText.Text = Localization.Format(Prefix + "total", ("count", snapshot!.TotalTrackCount.ToString("N0", Localization.Culture)));
        var language = Localization.Resolved + ":" + Localization.Culture.Name;
        if (ReferenceEquals(renderedSnapshot, snapshot) && renderedLanguage == language) return;
        RenderRows(FormatRows, snapshot.Formats, numeric: false);
        RenderRows(SampleRateRows, snapshot.SampleRates, numeric: true);
        RenderRows(BitDepthRows, snapshot.BitDepths, numeric: true);
        renderedSnapshot = snapshot;
        renderedLanguage = language;
    }

    private static void RenderRows(StackPanel target, IReadOnlyList<StoredAudioMetadataBucket> buckets, bool numeric)
    {
        target.Children.Clear();
        foreach (var bucket in buckets)
        {
            var label = bucket.Key is "unknown" or "other" ? Localization.Get(Prefix + bucket.Key)
                : numeric ? long.Parse(bucket.Key, CultureInfo.InvariantCulture).ToString("N0", Localization.Culture)
                : bucket.Key.ToUpperInvariant();
            var count = bucket.Count.ToString("N0", Localization.Culture);
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            var countText = new TextBlock { Text = count, TextAlignment = TextAlignment.Right, IsTextSelectionEnabled = true };
            Grid.SetColumn(countText, 1);
            row.Children.Add(countText);
            AutomationProperties.SetName(row, label + ": " + count);
            target.Children.Add(row);
        }
    }

    private async void RefreshClicked(object sender, RoutedEventArgs args)
    {
        if (Volatile.Read(ref retired) != 0) return;
        try { await model.RefreshAudioMetadataOverviewAsync(); }
        catch (Exception error)
        {
            PreviewLog.Write($"stored metadata refresh deferred: {error.GetType().Name}");
            Dismiss();
        }
    }
}
