using System.Text.Json;
using OFPlayer.WinUI.Core.Appearance;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private const double DefaultVolume = 0.8;

    private double rememberedVolume = DefaultVolume;
    private bool rememberVolume = true;
    private bool preferencesLoaded;
    private string themePreference = "system";
    private string christmasThemePreference = ChristmasTheme.Auto;
    private string languagePreference = DefaultLanguage;
    private string immersiveTaskbarModePreference = DefaultImmersiveTaskbarMode;
    private string closeBehaviorPreference = DefaultCloseBehavior;
    private string storageSummaryText = string.Empty;
    private CancellationTokenSource? volumeSaveDebounce;

    public double PreferredVolume => rememberedVolume;

    public bool RememberVolume => rememberVolume;

    private bool showTrackFormatColumn;
    public bool ShowTrackFormatColumn
    {
        get => showTrackFormatColumn;
        private set => SetProperty(ref showTrackFormatColumn, value);
    }

    public async Task SetShowTrackFormatColumnAsync(bool value)
    {
        if (client is null || value == ShowTrackFormatColumn) return;
        ShowTrackFormatColumn = value;
        await PersistPreferencesAsync(new { showTrackFormatColumn = value });
    }

    public string ThemePreference => themePreference;

    /// <summary>`auto` | `on` | `off` — seasonal Christmas theme preference.</summary>
    public string ChristmasThemePreference => christmasThemePreference;

    public bool IsChristmasThemeActive => ChristmasTheme.IsActive(christmasThemePreference, DateTime.Now);

    /// <summary>R4-2: `system` | `en` | `zh-CN`, mirroring the old LanguageOption.</summary>
    public string LanguagePreference => languagePreference;

    /// <summary>R4-2: `show` | `hide` — immersive taskbar mode, shared with the overlay button.</summary>
    public string ImmersiveTaskbarModePreference => immersiveTaskbarModePreference;

    /// <summary>R4-2: the taskbar is hidden only when the persisted mode says so.</summary>
    public bool ImmersiveTaskbarHidden => immersiveTaskbarModePreference == "hide";

    /// <summary>`ask` | `minimize` | `exit` — what closing the window does. Ask is the default.</summary>
    public string CloseBehaviorPreference => closeBehaviorPreference;

    public string StorageSummaryText
    {
        get => storageSummaryText;
        private set => SetProperty(ref storageSummaryText, value);
    }

    // ---- 音量记忆 ----

    /// <summary>Engine volume plus a debounced preferences write (rememberVolume).</summary>
    public async Task SetVolumePersistedAsync(double volume)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.SetVolumePersistedAsync");
        await RunPlaybackCommandAsync("playback_set_volume", new { volume });

        volumeSaveDebounce?.Cancel();
        volumeSaveDebounce?.Dispose();
        volumeSaveDebounce = new CancellationTokenSource();
        var token = volumeSaveDebounce.Token;

        _ = SaveVolumeAfterDelayAsync(token, volume);
    }

    private async Task SaveVolumeAfterDelayAsync(CancellationToken token, double volume)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.SaveVolumeAfterDelayAsync");
        try
        {
            await Task.Delay(800, token);

            if (rememberVolume)
            {
                rememberedVolume = Math.Clamp(volume, 0.0, 1.0);
                await PersistPreferencesAsync(new { volume = rememberedVolume });
                post(() => RaisePropertyChanged(nameof(PreferredVolume)));
            }
        }
        catch (OperationCanceledException)
        {
            // A newer volume change supersedes this write.
        }
    }

    // ---- 偏好（repeat/shuffle/volume；N3 设置页复用）----

    public async Task LoadPreferencesAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.LoadPreferencesAsync");
        if (client is null || preferencesLoaded)
        {
            return;
        }

        try
        {
            var result = await client.SendAsync("desktop_preferences_load", null, CancellationToken.None);
            preferencesLoaded = true;
            var preferences = result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("preferences", out var element) &&
                element.ValueKind == JsonValueKind.Object
                ? element
                : default;

            post(() =>
            {
                repeatMode = NormalizeRepeatMode(ReadString(preferences, "repeatMode"));
                shuffleEnabled = ReadBool(preferences, "shuffleEnabled", false);
                rememberVolume = ReadBool(preferences, "rememberVolume", true);
                rememberedVolume = Math.Clamp(ReadDouble(preferences, "volume", DefaultVolume), 0.0, 1.0);
                themePreference = NormalizeTheme(ReadString(preferences, "theme"));
                christmasThemePreference = ChristmasTheme.FromPreferences(preferences);

                // R4-2: the old model accepts legacy aliases for these two; read them the
                // same way so a profile written by the old client restores identically.
                languagePreference = NormalizeLanguage(
                    ReadString(preferences, "language")
                    ?? ReadString(preferences, "localePreference")
                    ?? ReadString(preferences, "locale"));
                immersiveTaskbarModePreference = NormalizeImmersiveTaskbarMode(
                    ReadString(preferences, "immersiveTaskbarMode")
                    ?? ReadString(preferences, "immersiveFullscreenMode"));
                closeBehaviorPreference = NormalizeCloseBehavior(ReadString(preferences, "closeBehavior"));
                smartPlaylistsPreference = NormalizeSmartPlaylists(ReadString(preferences, "smartPlaylists"));

                // M1b: storage-watch preferences (old scanDirectories / autoScanOnLaunch).
                autoScanOnLaunch = ReadBool(preferences, "autoScanOnLaunch", false);
                NewTracksFirst = ReadBool(preferences, "newTracksFirst", false);
                ArtistSortOption = ReadString(preferences, "artistSortOption") == "track-count" ? "track-count" : "name";
                RaisePropertyChanged(nameof(NewTracksFirst));
                RaisePropertyChanged(nameof(ArtistSortOption));
                libraryScanDirectories = ReadStringList(preferences, "scanDirectories");
                LoadCapsuleAppearance(preferences);
                LoadContentBackdrop(preferences);
                ShowTrackFormatColumn = ReadBool(preferences, "showTrackFormatColumn", false);
                LoadShuffleQueuePreference(preferences);

                RaisePropertyChanged(nameof(RepeatMode));
                RaisePropertyChanged(nameof(ShuffleEnabled));
                RaisePropertyChanged(nameof(PlayModeLabel));
                RaisePropertyChanged(nameof(PreferredVolume));
                RaisePropertyChanged(nameof(RememberVolume));
                RaisePropertyChanged(nameof(ThemePreference));
                RaisePropertyChanged(nameof(ChristmasThemePreference));
                RaisePropertyChanged(nameof(IsChristmasThemeActive));
                RaisePropertyChanged(nameof(LanguagePreference));
                RaisePropertyChanged(nameof(ImmersiveTaskbarModePreference));
                RaisePropertyChanged(nameof(ImmersiveTaskbarHidden));
                RaisePropertyChanged(nameof(CloseBehaviorPreference));
                RaisePropertyChanged(nameof(SmartPlaylistsPreference));
                RaisePropertyChanged(nameof(AutoScanOnLaunch));
                RaisePropertyChanged(nameof(LibraryScanDirectories));

                // D3: restore the persisted sort option (queried with defaults already).
                collectionSorting.Load(preferences);
                var savedSort = collectionSorting.Resolve(ActiveCollectionRef);

                if (!string.IsNullOrEmpty(savedSort) && savedSort != sortOption)
                {
                    sortOption = savedSort;
                    RaisePropertyChanged(nameof(SortOption));
                    _ = LoadFirstPageAsync();
                }
            });
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
    }

    private async Task PersistPreferencesAsync(object patch)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.PersistPreferencesAsync");
        if (client is null)
        {
            return;
        }

        try
        {
            await client.SendAsync("desktop_preferences_save", new { patch }, CancellationToken.None);
        }
        catch (Exception error)
        {
            OFPlayer_WinUI.Services.PreviewLog.Write(
                $"preferences save failed: {error.GetType().Name}: {error.Message}");
        }
    }

    private static string NormalizeRepeatMode(string? value) => value switch
    {
        PlaybackOrder.RepeatNone => PlaybackOrder.RepeatNone,
        PlaybackOrder.RepeatOne => PlaybackOrder.RepeatOne,
        _ => PlaybackOrder.RepeatAll,
    };

    private static string NormalizeTheme(string? value) => value is "light" or "dark" ? value : "system";

    // ---- R4-2：设置与多语言的取值域（与旧 src/models/preferences.ts 对齐）----
    //
    // The option sets and defaults are copied verbatim from the old model so the two
    // clients read and write the same values; anything unrecognised falls back to the
    // documented default instead of being written through.

    internal const string DefaultLanguage = "system";
    internal const string DefaultImmersiveTaskbarMode = "show";
    internal const string DefaultCloseBehavior = "ask";

    internal static readonly string[] LanguageOptions = { "system", "en", "zh-CN", "ja", "fr", "de" };
    internal static readonly string[] ImmersiveTaskbarModeOptions = { "show", "hide" };

    private static string NormalizeLanguage(string? value) =>
        value is "system" or "en" or "zh-CN" or "ja" or "fr" or "de" ? value : DefaultLanguage;

    private static string NormalizeImmersiveTaskbarMode(string? value) =>
        value is "show" or "hide" ? value : DefaultImmersiveTaskbarMode;

    private static string NormalizeCloseBehavior(string? value) =>
        value is "ask" or "minimize" or "exit" ? value : DefaultCloseBehavior;

    // ---- N3 设置：记忆音量 / 诊断同意 / 主题 / 存储分析 ----

    public async Task SetRememberVolumeAsync(bool value)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.SetRememberVolumeAsync");
        rememberVolume = value;
        post(() => RaisePropertyChanged(nameof(RememberVolume)));
        await PersistPreferencesAsync(new { rememberVolume = value });
    }

    public async Task SetThemeAsync(string theme)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.SetThemeAsync");
        themePreference = NormalizeTheme(theme);
        post(() => RaisePropertyChanged(nameof(ThemePreference)));
        await PersistPreferencesAsync(new { theme = themePreference });
    }

    public async Task SetChristmasThemeEnabledAsync(bool enabled)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.SetChristmasThemeEnabledAsync");
        var next = ChristmasTheme.ChoosePreference(enabled, DateTime.Now);
        if (next == christmasThemePreference && IsChristmasThemeActive == enabled) return;
        christmasThemePreference = next;
        post(() =>
        {
            RaisePropertyChanged(nameof(ChristmasThemePreference));
            RaisePropertyChanged(nameof(IsChristmasThemeActive));
        });
        await PersistPreferencesAsync(new { christmasTheme = christmasThemePreference });
    }

    /// <summary>
    /// R4-2: language selection. Persisted under the old client's primary key; a
    /// restart re-reads it and the localization service follows it live.
    /// </summary>
    public async Task SetLanguageAsync(string language)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.SetLanguageAsync");
        languagePreference = NormalizeLanguage(language);
        post(() => RaisePropertyChanged(nameof(LanguagePreference)));
        await PersistPreferencesAsync(new { language = languagePreference });
    }

    /// <summary>
    /// R4-2: immersive taskbar mode. Persisted so the settings selector and the
    /// in-overlay taskbar button stay in sync across entries and restarts.
    /// </summary>
    public async Task SetImmersiveTaskbarModeAsync(string mode)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.SetImmersiveTaskbarModeAsync");
        immersiveTaskbarModePreference = NormalizeImmersiveTaskbarMode(mode);
        post(() =>
        {
            RaisePropertyChanged(nameof(ImmersiveTaskbarModePreference));
            RaisePropertyChanged(nameof(ImmersiveTaskbarHidden));
        });
        await PersistPreferencesAsync(new { immersiveTaskbarMode = immersiveTaskbarModePreference });
    }

    /// <summary>
    /// What closing the window does: ask every time, minimize, or quit. Stored with the
    /// other preferences, so the close dialog's "don't ask again" and the settings
    /// selector read and write the same value.
    /// </summary>
    public async Task SetCloseBehaviorAsync(string behavior)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.SetCloseBehaviorAsync");
        closeBehaviorPreference = NormalizeCloseBehavior(behavior);
        post(() => RaisePropertyChanged(nameof(CloseBehaviorPreference)));
        await PersistPreferencesAsync(new { closeBehavior = closeBehaviorPreference });
    }

    /// <summary>Fills the settings storage section from `desktop_storage_analyze`.</summary>
    public async Task RefreshStorageSummaryAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.RefreshStorageSummaryAsync");
        if (client is null)
        {
            return;
        }

        try
        {
            var result = await client.SendAsync("desktop_storage_analyze", null, CancellationToken.None);
            var lines = new List<string>();

            if (result.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in result.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Number)
                    {
                        lines.Add($"{property.Name}: {FormatBytes(property.Value.GetDouble())}");
                    }
                    else if (property.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var nested in property.Value.EnumerateObject())
                        {
                            if (nested.Value.ValueKind == JsonValueKind.Number)
                            {
                                lines.Add($"{nested.Name}: {FormatBytes(nested.Value.GetDouble())}");
                            }
                        }
                    }
                }
            }

            post(() => StorageSummaryText = lines.Count > 0
                ? string.Join(Environment.NewLine, lines)
                : Services.Localization.Get("storage.noData"));
        }
        catch (Exception error)
        {
            ReportCommandError(error);
            var reasonKey = Services.FailureText.Key(error, "storage analysis failed");
            post(() => StorageSummaryText = Services.Localization.Format("storage.analysisFailed", ("reason", Services.Localization.Get(reasonKey))));
        }
    }

    private static string FormatBytes(double bytes) => bytes switch
    {
        >= 1_048_576 => (bytes / 1_048_576).ToString("0.##", Services.Localization.Culture) + " MB",
        >= 1_024 => (bytes / 1_024).ToString("0.#", Services.Localization.Culture) + " KB",
        _ => bytes.ToString("0", Services.Localization.Culture) + " B",
    };
}
