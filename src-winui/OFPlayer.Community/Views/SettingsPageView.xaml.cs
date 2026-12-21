using System.ComponentModel;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using OFPlayer_WinUI.ViewModels;
using OFPlayer_WinUI.Services;
using OFPlayer.WinUI.Core.Playback;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Community Edition settings page: Appearance, Playback, Library, and About &amp; Privacy.
/// </summary>
public sealed partial class SettingsPageView : UserControl
{
    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        using var perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("layout.settings.measure");
        return base.MeasureOverride(availableSize);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        using var perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("layout.settings.arrange");
        return base.ArrangeOverride(finalSize);
    }

    private MainViewModel? viewModel;
    private bool updating;
    private string? audioEngineOptionsSignature;
    private string? outputDeviceSignature;
    private AudioPathInput? shownAudioPath;
    private string? shownAudioPathLanguage;
    private bool signalPathWasExpanded;
    private string? lastAudioPlaybackState;
    private DateTimeOffset lastAudioEngineRefresh;
    private long visibilityToken;
    private bool pageLoaded;
    private bool initialDataLoaded;
    private bool applyScheduled;
    private int applyScheduleGeneration;
    private string? lastAppliedLanguage;

    public SettingsPageView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public void SelectTab(string tab)
    {
        SettingsPivot.SelectedItem = tab switch
        {
            "playback" => PlaybackTab,
            "library" => LibraryTab,
            "about" => AboutTab,
            _ => AppearanceTab,
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("SettingsPageView.xaml.OnLoaded");
        viewModel = MainViewModel.Active;
        if (viewModel is null) return;

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.NavigationChanged += OnCatalogStructureChanged;
        pageLoaded = true;
        visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
        Localization.LanguageChanged += OnLanguageChanged;
        if (Visibility == Visibility.Visible) RefreshVisiblePage(firstLoad: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("SettingsPageView.xaml.OnUnloaded");
        CloseAudioMetadataOverviewDialog();
        Localization.LanguageChanged -= OnLanguageChanged;
        if (pageLoaded) UnregisterPropertyChangedCallback(VisibilityProperty, visibilityToken);
        pageLoaded = false;
        ++applyScheduleGeneration;
        applyScheduled = false;
        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.NavigationChanged -= OnCatalogStructureChanged;
        }
    }

    private void OnLanguageChanged()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("SettingsPageView.xaml.OnLanguageChanged");
        ScheduleApply();
    }

    private void OnCatalogStructureChanged() => ScheduleApply();

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        if (!pageLoaded) return;
        if (Visibility == Visibility.Visible)
        {
            ++applyScheduleGeneration;
            applyScheduled = false;
            RefreshVisiblePage(firstLoad: false);
        }
        else
        {
            CloseAudioMetadataOverviewDialog();
            ++applyScheduleGeneration;
            applyScheduled = false;
        }
    }

    private void RefreshVisiblePage(bool firstLoad)
    {
        if (viewModel is null) return;
        lastAudioPlaybackState = $"{viewModel.Playback.Status}:{viewModel.Playback.ActiveTrackId}";
        lastAudioEngineRefresh = DateTimeOffset.UtcNow;
        Apply();
        _ = viewModel.RefreshAudioEngineAsync();
        _ = viewModel.RefreshOutputDevicesAsync();
        if (firstLoad || !initialDataLoaded)
        {
            initialDataLoaded = true;
            _ = viewModel.RefreshLyricsScanDirectoriesAsync();
            _ = viewModel.LoadListeningStatsAsync();
            _ = viewModel.RefreshDiagnosticsStatusAsync();
        }
    }

    private void ScheduleApply()
    {
        if (!pageLoaded || Visibility != Visibility.Visible) return;
        if (applyScheduled) return;
        applyScheduled = true;
        var generation = applyScheduleGeneration;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (generation != applyScheduleGeneration) return;
                applyScheduled = false;
                Apply();
            }))
        {
            applyScheduled = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!pageLoaded || Visibility != Visibility.Visible) return;
        if (args.PropertyName == nameof(MainViewModel.Playback))
        {
            if (viewModel is not null && !viewModel.AudioEngineBusy)
            {
                var playbackState = $"{viewModel.Playback.Status}:{viewModel.Playback.ActiveTrackId}";
                var now = DateTimeOffset.UtcNow;
                if (playbackState != lastAudioPlaybackState || now - lastAudioEngineRefresh >= TimeSpan.FromSeconds(5))
                {
                    lastAudioPlaybackState = playbackState;
                    lastAudioEngineRefresh = now;
                    _ = viewModel.RefreshAudioEngineAsync();
                }
            }
            ApplyAudioOutputIfChanged();
            return;
        }
        if (args.PropertyName == nameof(MainViewModel.CurrentTrackDetail))
        {
            ApplyAudioOutputIfChanged();
            return;
        }
        if (args.PropertyName == nameof(MainViewModel.ImportStatusText))
        {
            if (viewModel?.IsManualLibraryScanRunning == true) ApplyManualLibraryScanStatus();
            return;
        }
        if (args.PropertyName == nameof(MainViewModel.CapsuleAppearance))
        {
            ApplyCapsuleAppearanceOnly();
            return;
        }
        if (args.PropertyName is nameof(MainViewModel.ContentBackdrop) or nameof(MainViewModel.ShownContentBackdrop)
            or nameof(MainViewModel.ShowTrackFormatColumn))
        {
            ApplyBackdropOnly();
            return;
        }
        switch (args.PropertyName)
        {
            case nameof(MainViewModel.ThemePreference):
            case nameof(MainViewModel.ChristmasThemePreference):
            case nameof(MainViewModel.IsChristmasThemeActive):
            case nameof(MainViewModel.NewTracksFirst):
            case nameof(MainViewModel.CloseBehaviorPreference):
            case nameof(MainViewModel.SmartPlaylistsPreference):
            case nameof(MainViewModel.RememberVolume):
            case nameof(MainViewModel.LyricsScanDirectories):
            case nameof(MainViewModel.StorageSummaryText):
            case nameof(MainViewModel.OutputDeviceLabel):
            case nameof(MainViewModel.IsConnected):
            case nameof(MainViewModel.AudioMetadataOverviewAvailable):
            case nameof(MainViewModel.ListeningStatsText):
            case nameof(MainViewModel.StorageMaintenanceStatus):
            case nameof(MainViewModel.CanReset):
            case nameof(MainViewModel.IsImporting):
            case nameof(MainViewModel.ActiveLibraryId):
            case nameof(MainViewModel.IsRemoteMode):
            case nameof(MainViewModel.IsManualLibraryScanRunning):
            case nameof(MainViewModel.ManualLibraryScanStatusText):
            case nameof(MainViewModel.AutoScanOnLaunch):
            case nameof(MainViewModel.LibraryScanDirectories):
            case nameof(MainViewModel.DiagnosticsStatusText):
            case nameof(MainViewModel.AudioEngineStatus):
            case nameof(MainViewModel.AudioEngineBusy):
            case nameof(MainViewModel.AudioEngineRequestError):
                ScheduleApply();
                break;
        }
    }

    private void Apply()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("SettingsPageView.xaml.Apply");
        if (viewModel is null || updating) return;
        if (!pageLoaded || Visibility != Visibility.Visible) return;

        updating = true;

        if (lastAppliedLanguage != Localization.Preference)
        {
            ApplyStrings();
            lastAppliedLanguage = Localization.Preference;
            foreach (var selector in new[] { ThemeSelector, LanguageSelector, TaskbarSelector, CloseBehaviorSelector, SmartPlaylistsSelector }) selector.SelectedIndex = -1;
            ApplyCapsuleStrings();
            ApplyBackdropStrings();
        }
        ShowSettingsStatus(viewModel.IsConnected ? string.Empty : Localization.Get("settings.notReady"));
        ThemeSelector.SelectedIndex = viewModel.ThemePreference switch { "light" => 1, "dark" => 2, _ => 0 };
        ChristmasThemeSwitch.IsOn = viewModel.IsChristmasThemeActive;
        ChristmasThemeSwitch.IsEnabled = viewModel.IsConnected;
        LanguageSelector.SelectedIndex = viewModel.LanguagePreference switch { "en" => 1, "zh-CN" => 2, "ja" => 3, "fr" => 4, "de" => 5, _ => 0 };
        TaskbarSelector.SelectedIndex = viewModel.ImmersiveTaskbarModePreference == "hide" ? 1 : 0;
        CloseBehaviorSelector.SelectedIndex = viewModel.CloseBehaviorPreference switch { "minimize" => 1, "exit" => 2, _ => 0 };
        SmartPlaylistsSelector.SelectedIndex = viewModel.SmartPlaylistsPreference == "collapsed" ? 1 : 0;
        ApplyCapsuleAppearance();
        ApplyBackdrop();
        ApplyAudioEngine();
        ApplyOutputDevices();
        ApplySignalPath(force: true);
        RememberVolumeToggle.IsOn = viewModel.RememberVolume;
        DataRootText.Text = viewModel.DataRootText;
        AboutText.Text = Localization.Format("settings.about.version", ("version", CommunityVersionText()));

        ScanDirectoryList.ItemsSource = viewModel.LyricsScanDirectories;
        AutoScanToggle.IsOn = viewModel.AutoScanOnLaunch;
        NewTracksFirstToggle.IsOn = viewModel.NewTracksFirst;
        LibraryScanList.ItemsSource = viewModel.LibraryScanDirectories;
        RunLibraryScanButton.IsEnabled = viewModel.CanRunManualLibraryScan;
        RunLibraryScanButton.Content = Localization.Get(viewModel.IsManualLibraryScanRunning ? "settings.library.scanning" : "settings.library.scanNow");
        ApplyManualLibraryScanStatus();
        DiagnosticsStatus.Text = string.IsNullOrEmpty(viewModel.DiagnosticsStatusText)
            ? Localization.Get("settings.privacy.notLoaded")
            : viewModel.DiagnosticsStatusText;
        ListeningStats.Text = string.IsNullOrEmpty(viewModel.ListeningStatsText) ? Localization.Get("settings.library.stats.empty") : viewModel.ListeningStatsText;
        ApplyAudioMetadataOverviewEntry();
        StorageMaintenance.Text = viewModel.StorageMaintenanceStatus;
        ResetButton.IsEnabled = viewModel.CanReset;

        updating = false;
    }

    private static string CommunityVersionText()
    {
        var assembly = typeof(SettingsPageView).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return plus > 0 && informational.Length - plus - 1 > 7
                ? informational[..(plus + 8)]
                : informational;
        }
        return assembly.GetName().Version?.ToString(3) ?? "0.0.0-dev";
    }

    private void ShowSettingsStatus(string text)
    {
        SettingsStatus.Text = text;
        SettingsStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyManualLibraryScanStatus()
    {
        if (viewModel is null) return;
        ManualLibraryScanStatus.Text = viewModel.IsManualLibraryScanRunning &&
            !string.IsNullOrWhiteSpace(viewModel.ImportStatusText)
                ? viewModel.ImportStatusText
                : viewModel.ManualLibraryScanStatusText;
        ManualLibraryScanStatus.Visibility = string.IsNullOrWhiteSpace(ManualLibraryScanStatus.Text)
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyStrings()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("SettingsPageView.xaml.ApplyStrings");
        var text = Localization.Get;

        SettingsTitle.Text = text("settings.title");
        AppearanceTab.Header = text("settings.category.appearance");
        PlaybackTab.Header = text("settings.category.playback");
        LibraryTab.Header = text("settings.category.library");
        PrivacyHeading.Text = text("settings.category.privacy");
        AboutTab.Header = text("settings.category.about");
        ThemeLabel.Text = text("settings.appearance.theme");
        ThemeSystemItem.Content = text("settings.appearance.theme.system");
        ThemeLightItem.Content = text("settings.appearance.theme.light");
        ThemeDarkItem.Content = text("settings.appearance.theme.dark");

        ChristmasThemeLabel.Text = text("settings.appearance.christmas");
        ChristmasThemeHint.Text = text("settings.appearance.christmas.hint");
        ChristmasThemeSwitch.OnContent = text("settings.general.on");
        ChristmasThemeSwitch.OffContent = text("settings.general.off");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ChristmasThemeSwitch, ChristmasThemeLabel.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(ChristmasThemeSwitch, ChristmasThemeHint.Text);

        LanguageLabel.Text = text("settings.appearance.language");
        LanguageSystemItem.Content = text("settings.appearance.language.system");
        LanguageEnglishItem.Content = text("settings.appearance.language.en");
        LanguageChineseItem.Content = text("settings.appearance.language.zh-CN");
        LanguageJapaneseItem.Content = text("settings.appearance.language.ja");
        LanguageFrenchItem.Content = text("settings.appearance.language.fr");
        LanguageGermanItem.Content = text("settings.appearance.language.de");

        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ThemeSelector, text("settings.appearance.theme"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LanguageSelector, text("settings.appearance.language"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TaskbarSelector, text("settings.appearance.taskbar"));

        TaskbarLabel.Text = text("settings.appearance.taskbar");
        TaskbarShowItem.Content = text("settings.appearance.taskbar.show");
        TaskbarHideItem.Content = text("settings.appearance.taskbar.hide");
        TaskbarHint.Text = text("settings.appearance.taskbar.hint");

        VolumeTitle.Text = text("settings.playback.volume");
        RememberVolumeToggle.Header = text("settings.playback.rememberVolume");
        RememberVolumeToggle.OnContent = text("settings.general.on");
        RememberVolumeToggle.OffContent = text("settings.general.off");
        AudioOutputTitle.Text = text("audio.output.title");
        OutputTitle.Text = text("settings.playback.output");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(OutputDeviceSelector, text("settings.playback.output"));
        SignalPathTitle.Text = text("audio.path.title");
        CloseBehaviorLabel.Text = text("settings.playback.close");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CloseBehaviorSelector, text("settings.playback.close"));
        CloseBehaviorAskItem.Content = text("settings.playback.close.ask");
        CloseBehaviorMinimizeItem.Content = text("settings.playback.close.minimize");
        CloseBehaviorExitItem.Content = text("settings.playback.close.exit");
        CloseBehaviorHint.Text = text("settings.playback.close.hint");
        SmartPlaylistsLabel.Text = text("settings.appearance.smartPlaylists");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SmartPlaylistsSelector, text("settings.appearance.smartPlaylists"));
        SmartPlaylistsExpandedItem.Content = text("settings.appearance.smartPlaylists.expanded");
        SmartPlaylistsCollapsedItem.Content = text("settings.appearance.smartPlaylists.collapsed");
        SmartPlaylistsHint.Text = text("settings.appearance.smartPlaylists.hint");
        AudioEngineLabel.Text = text("settings.playback.audioEngine");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AudioEngineSelector, text("settings.playback.audioEngine"));

        MusicFoldersTitle.Text = text("settings.library.folders");
        MusicFoldersNote.Text = text("settings.library.folders.note");
        AddLibraryScanButton.Content = AddLyricFolderButton.Content = text("settings.library.addFolder");
        RemoveLibraryScanButton.Content = RemoveLyricFolderButton.Content = text("settings.library.removeFolder");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LibraryScanList, text("settings.library.folders"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ScanDirectoryList, text("settings.library.lyricFolders"));
        AutoScanToggle.Header = text("settings.library.autoScan");
        NewTracksFirstToggle.Header = text("settings.library.newTracksFirst");
        NewTracksFirstToggle.OnContent = text("settings.general.on");
        NewTracksFirstToggle.OffContent = text("settings.general.off");
        AutoScanToggle.OnContent = text("settings.general.on");
        AutoScanToggle.OffContent = text("settings.general.off");
        LyricFoldersTitle.Text = text("settings.library.lyricFolders");
        LyricFoldersNote.Text = text("settings.library.lyricFolders.note");
        StorageTitle.Text = text("settings.library.storage");
        StorageNote.Text = text("settings.library.storage.note");
        StorageButton.Content = text("settings.library.storage.open");
        StatsTitle.Text = text("settings.library.stats");
        StatsButton.Content = text("settings.library.stats.open");
        DataTitle.Text = text("settings.library.data");
        AudioMetadataOverviewTitle.Text = text("library.audioMetadataOverview.title");
        AudioMetadataOverviewNote.Text = text("library.audioMetadataOverview.note");
        AudioMetadataOverviewButton.Content = text("library.audioMetadataOverview.open");
        ResetNote.Text = text("settings.library.reset.note");
        ResetButton.Content = text("settings.about.reset");

        CommunityAboutSummary.Text = Localization.GetCommunity("community.about.summary");
        CommunityLicenseNote.Text = Localization.GetCommunity("community.about.license");
        CommunityPrivacyTitle.Text = Localization.GetCommunity("community.privacy.title");
        CommunityPrivacyBody.Text = Localization.GetCommunity("community.privacy.body");
        CommunityActivityNote.Text = Localization.GetCommunity("community.privacy.activity");
        DiagnosticsTitle.Text = text("settings.privacy.diagnostics");
        RefreshDiagnosticsButton.Content = text("common.refresh");
    }

    private void ApplyAudioEngine()
    {
        if (viewModel is null) return;
        var status = viewModel.AudioEngineStatus;
        var signature = status is null ? string.Empty :
            Localization.Preference + ":" + string.Join("|", status.Engines.Select(engine => $"{engine.Id}:{engine.Available}"));
        if (signature != audioEngineOptionsSignature)
        {
            audioEngineOptionsSignature = signature;
            AudioEngineSelector.Items.Clear();
            if (status is not null)
                foreach (var engine in status.Engines)
                    AudioEngineSelector.Items.Add(new ComboBoxItem
                    {
                        Tag = engine.Id,
                        Content = EngineName(engine) + (engine.Available ? string.Empty : $" ({Localization.Get("settings.playback.audioEngine.unavailable")})"),
                        IsEnabled = engine.Available,
                    });
        }
        if (status is not null)
        {
            var preferred = AudioEngineSelector.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => (string?)item.Tag == status.PreferredEngine);
            if (!ReferenceEquals(AudioEngineSelector.SelectedItem, preferred)) AudioEngineSelector.SelectedItem = preferred;
        }
        var view = AudioOutputPresentation.Engine(status, viewModel.IsConnected, false,
            false, viewModel.AudioEngineRequestError, MainViewModel.AudioText);
        AudioEngineSelector.IsEnabled = view.Selectable && viewModel.IsConnected && !viewModel.AudioEngineBusy && status is not null;
        AudioEngineStatusText.Text = view.Status;
        ShowNote(ExclusiveOutputHint, view.Help);
        ShowNote(AudioEngineNotice, view.Notice);
        ShowNote(ExclusiveDiagnosticsText, EngineeringDetails.Visible
            ? AudioOutputPresentation.Diagnostics(status?.ExclusiveDiagnostics, Localization.Culture, MainViewModel.AudioText) : null);
    }

    private static string EngineName(AudioEngineOption option) => Localization.Get(AudioOutputPresentation.EngineKey(option.Id));

    private static void ShowNote(TextBlock block, string? text)
    {
        block.Text = text ?? string.Empty;
        block.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void AudioEngineChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || viewModel is null || AudioEngineSelector.SelectedItem is not ComboBoxItem item || item.Tag is not string engine) return;
        await viewModel.SetAudioEngineAsync(engine);
    }

    private void ApplyOutputDevices()
    {
        if (viewModel is null) return;
        var view = AudioOutputPresentation.Devices(viewModel.AudioEngineStatus?.PreferredEngine,
            viewModel.OutputDevices.Select(device => new AudioDeviceOption(device.Id, device.Name, device.IsDefault)).ToArray(),
            viewModel.OutputPreferredDeviceId, viewModel.OutputPrefersSystemDefault, viewModel.OutputPreferredDeviceAvailable,
            viewModel.OutputActiveDeviceName, MainViewModel.AudioText);
        var wasUpdating = updating;
        updating = true;
        var signature = Localization.Preference + "|" + string.Join("|", view.Choices.Select(choice => choice.Id + "=" + choice.Label));
        if (signature != outputDeviceSignature)
        {
            outputDeviceSignature = signature;
            OutputDeviceSelector.Items.Clear();
            foreach (var choice in view.Choices)
                OutputDeviceSelector.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Id ?? string.Empty });
        }
        OutputDeviceSelector.SelectedIndex = view.SelectedIndex;
        OutputDeviceSelector.IsEnabled = view.Selectable && viewModel.IsConnected;
        ShowNote(OutputDeviceText, view.Note);
        updating = wasUpdating;
    }

    private async void OutputDeviceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || viewModel is null || OutputDeviceSelector.SelectedItem is not ComboBoxItem item || item.Tag is not string id) return;
        var deviceId = id.Length == 0 ? null : id;
        if (deviceId == (viewModel.OutputPrefersSystemDefault ? null : viewModel.OutputPreferredDeviceId)) return;
        await viewModel.SetOutputDeviceAsync(deviceId);
    }

    private void ApplyAudioOutputIfChanged()
    {
        if (viewModel is null) return;
        ApplySignalPath(force: false);
    }

    private void ApplySignalPath(bool force)
    {
        if (viewModel is null) return;
        var input = viewModel.AudioPathInput;
        if (!force && input == shownAudioPath && shownAudioPathLanguage == Localization.Preference) return;
        shownAudioPath = input;
        shownAudioPathLanguage = Localization.Preference;
        var view = AudioOutputPresentation.Path(input, Localization.Culture, MainViewModel.AudioText, EngineeringDetails.Visible);
        SignalPathSummary.Text = view.Summary;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SignalPathExpander, Localization.Get("audio.path.title") + " " + view.Summary);
        var note = (Style)Resources["SettingsNote"];
        SignalPathStages.Children.Clear();
        SignalPathStages.RowDefinitions.Clear();
        for (var row = 0; row < view.Stages.Count; row++)
        {
            SignalPathStages.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = view.Stages[row].Label, Style = note, VerticalAlignment = VerticalAlignment.Center };
            var value = new TextBlock { Text = view.Stages[row].Value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(label, row);
            Grid.SetRow(value, row);
            Grid.SetColumn(value, 1);
            SignalPathStages.Children.Add(label);
            SignalPathStages.Children.Add(value);
        }
        SignalPathStages.Visibility = view.Stages.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SignalPathFacts.Children.Clear();
        foreach (var fact in view.Facts)
        {
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.Children.Add(new TextBlock { Text = "\u2022", Style = note });
            var text = new TextBlock { Text = fact, Style = note };
            Grid.SetColumn(text, 1);
            line.Children.Add(text);
            SignalPathFacts.Children.Add(line);
        }
        SignalPathFacts.Visibility = view.Facts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (!view.Available && SignalPathExpander.IsEnabled)
        {
            signalPathWasExpanded = SignalPathExpander.IsExpanded;
            SignalPathExpander.IsExpanded = false;
            SignalPathExpander.IsEnabled = false;
        }
        else if (view.Available && !SignalPathExpander.IsEnabled)
        {
            SignalPathExpander.IsEnabled = true;
            SignalPathExpander.IsExpanded = signalPathWasExpanded;
        }
    }

    private async void ThemeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || viewModel is null) return;
        if (ThemeSelector.SelectedItem is ComboBoxItem item && item.Tag is string theme)
            await viewModel.SetThemeAsync(theme);
    }

    private async void ChristmasThemeToggled(object sender, RoutedEventArgs args)
    {
        if (updating || viewModel is null) return;
        await viewModel.SetChristmasThemeEnabledAsync(ChristmasThemeSwitch.IsOn);
    }

    private async void LanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || viewModel is null || LanguageSelector.SelectedItem is not ComboBoxItem item || item.Tag is not string language)
            return;
        await viewModel.SetLanguageAsync(language);
        Localization.ApplyPreference(viewModel.LanguagePreference);
        Apply();
    }

    private async void TaskbarModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || viewModel is null || TaskbarSelector.SelectedItem is not ComboBoxItem item || item.Tag is not string mode)
            return;
        await viewModel.SetImmersiveTaskbarModeAsync(mode);
        OFPlayer.Community.MainWindow.Current?.ApplyImmersiveTaskbarPreference();
        Apply();
    }

    private async void CloseBehaviorChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || viewModel is null || CloseBehaviorSelector.SelectedItem is not ComboBoxItem item || item.Tag is not string behavior)
            return;
        await viewModel.SetCloseBehaviorAsync(behavior);
    }

    private async void SmartPlaylistsChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || viewModel is null || SmartPlaylistsSelector.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        await viewModel.SetSmartPlaylistsAsync(mode);
    }

    private async void RememberVolumeToggled(object sender, RoutedEventArgs args)
    {
        if (updating || viewModel is null) return;
        await viewModel.SetRememberVolumeAsync(RememberVolumeToggle.IsOn);
    }

    private async void AddScanDirectory(object sender, RoutedEventArgs args)
    {
        if (viewModel is null) return;
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            var handle = PickerHost.MainWindowHandle;
            if (handle != IntPtr.Zero) WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null) await viewModel.AddLyricsScanDirectoryAsync(folder.Path);
        }
        catch (Exception error)
        {
            PreviewLog.Write($"scan dir picker failed: {error.GetType().Name}: {error.Message}");
        }
    }

    private async void RemoveScanDirectory(object sender, RoutedEventArgs args)
    {
        if (viewModel is null) return;
        if (ScanDirectoryList.SelectedItem is string directory)
            await viewModel.RemoveLyricsScanDirectoryAsync(directory);
        else
            ShowSettingsStatus(Localization.Get("settings.library.selectFolderFirst"));
    }

    private async void ResetAllData(object sender, RoutedEventArgs args)
    {
        if (viewModel is null || !viewModel.CanReset) return;
        var dialog = new ContentDialog
        {
            Title = Localization.Get("settings.library.reset.title"),
            Content = new TextBlock { Text = Localization.Get("settings.library.reset.body"), TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
            PrimaryButtonText = Localization.Get("settings.library.reset.confirm"),
            CloseButtonText = Localization.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await viewModel.ResetAllDataAsync();
    }

    private async void AnalyzeStorage(object sender, RoutedEventArgs args)
    {
        if (viewModel is null) return;
        await new StorageAnalysisDialog(viewModel) { XamlRoot = XamlRoot }.ShowAsync();
    }

    private async void OpenStats(object sender, RoutedEventArgs args)
    {
        if (viewModel is null) return;
        var dialog = new ListeningStatsDialog { XamlRoot = XamlRoot };
        dialog.Initialize(viewModel.LoadStatsSnapshotAsync);
        await dialog.ShowAsync();
    }

    private async void AutoScanToggled(object sender, RoutedEventArgs args)
    {
        if (updating || viewModel is null) return;
        await viewModel.SetAutoScanOnLaunchAsync(AutoScanToggle.IsOn);
    }

    private async void NewTracksFirstToggled(object sender, RoutedEventArgs args)
    {
        if (!updating && viewModel is not null) await viewModel.SetNewTracksFirstAsync(NewTracksFirstToggle.IsOn);
    }

    private async void AddLibraryScanDirectory(object sender, RoutedEventArgs args)
    {
        if (viewModel is null) return;
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            var handle = PickerHost.MainWindowHandle;
            if (handle != IntPtr.Zero) WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null) await viewModel.AddLibraryScanDirectoryAsync(folder.Path);
        }
        catch (Exception error)
        {
            PreviewLog.Write($"library scan dir picker failed: {error.GetType().Name}: {error.Message}");
        }
    }

    private async void RunLibraryScanNow(object sender, RoutedEventArgs args)
    {
        if (viewModel?.CanRunManualLibraryScan != true) return;
        await viewModel.RunManualLibraryScanAsync();
    }

    private async void RemoveLibraryScanDirectory(object sender, RoutedEventArgs args)
    {
        if (viewModel is null) return;
        if (LibraryScanList.SelectedItem is string directory)
            await viewModel.RemoveLibraryScanDirectoryAsync(directory);
        else
            ShowSettingsStatus(Localization.Get("settings.library.selectFolderFirst"));
    }

    private async void RefreshDiagnostics(object sender, RoutedEventArgs args)
    {
        if (viewModel is not null) await viewModel.RefreshDiagnosticsStatusAsync();
    }
}
