using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using OFPlayer.WinUI.Core.MusicTools;
using OFPlayer.WinUI.Core.MusicTools.Doodles;
using OFPlayer_WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace OFPlayer_WinUI.Views;

/// <summary>Native, file-scoped music utilities. No player session, account or data-root dependency.</summary>
public sealed partial class MusicToolsView : UserControl
{
    private static readonly string[] Formats = ["wav", "flac", "mp3", "m4a", "opus", "ogg"];
    private readonly MusicToolsClient client = new();
    private string tool = MusicToolsCatalog.All[0].Id;
    private string[] paths = [];
    private string? outputFolder;
    private double offsetMs;
    private bool clampNegative = true;
    private double tailSeconds = 3;
    private bool preserveMultiline = true;
    private string filenameTemplate = "{artist} - {title}";
    private string format = "flac";
    private double bitrateKbps = 192;
    private bool rebuilding;
    private bool busy;
    private bool checkingCapabilities;
    private bool workerReady;
    private bool capabilitiesChecked;
    private bool subscribed;
    private bool inWorkbench;
    private bool pasteOpen;
    private string? capabilityError;
    private HashSet<string> availableTools = new(StringComparer.Ordinal);
    private HashSet<string> encoderFormats = new(StringComparer.Ordinal);
    private CancellationTokenSource? jobCancellation;
    private CancellationTokenSource? capabilityCancellation;
    private Task? runningJob;
    private Task? capabilityJob;
    private long revision;
    private string? previewFingerprint;
    private JsonElement previewEntries;
    private bool cuePreviewValid;
    private MusicToolResult? result;
    private string? resultTool;
    private string statusKey = "tools.ready";
    private string? statusReason;
    private Microsoft.UI.Xaml.Controls.Canvas? spectrumCanvas;
    private TextBlock? spectrumScale;
    private double minimumFrequency = 20;
    private double maximumFrequency = 24000;
    private readonly List<MusicToolCompletedItem> publishedFiles = [];

    public MusicToolsView()
    {
        InitializeComponent();
        BuildGallery();
        SwitchToolMenu.Opening += (_, _) =>
        {
            foreach (var item in SwitchToolMenu.Items.OfType<ToggleMenuFlyoutItem>()) item.IsChecked = (string)item.Tag == tool;
        };
        DropZone.SizeChanged += (_, change) => { if (change.PreviousSize.Width != change.NewSize.Width) LayoutDropZone(); };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) => Recolor();
        // MainWindow hides the page while another one is shown; the doodles stop with it.
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => SuspendStages());
        // A closed notice would still take a share of the bench's spacing.
        foreach (var notice in new[] { ComponentNotice, PublishedFilesNotice })
        {
            static void Fold(DependencyObject sender, DependencyProperty _) =>
                ((InfoBar)sender).Visibility = ((InfoBar)sender).IsOpen ? Visibility.Visible : Visibility.Collapsed;
            Fold(notice, InfoBar.IsOpenProperty);
            notice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, Fold);
        }
        RefreshLanguage();
        SuspendStages();
    }

    private static string L(string key) => Localization.Get(key);
    private static string F(string key, params (string Name, string Value)[] args) => Localization.Format(key, args);
    private MusicToolInfo Info => MusicToolsCatalog.Get(tool);
    private bool IsLyrics => Info.AcceptsText;
    private bool IsExport => Info.NeedsOutputFolder;
    private bool HasInput => IsLyrics ? !string.IsNullOrWhiteSpace(LyricsInput.Text) || paths.Length == 1 : paths.Length > 0;

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        Recolor();
        if (!subscribed) { Localization.LanguageChanged += RefreshLanguage; subscribed = true; }
        if (!capabilitiesChecked) { capabilityJob = CheckCapabilitiesAsync(); await capabilityJob; }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (subscribed) { Localization.LanguageChanged -= RefreshLanguage; subscribed = false; }
        LeavePage();
        capabilityCancellation?.Cancel();
    }

    public void LeavePage()
    {
        if (!busy) return;
        revision++;
        jobCancellation?.Cancel();
        SetStatus("tools.cancelled");
    }

    public async Task StopAsync()
    {
        LeavePage();
        capabilityCancellation?.Cancel();
        if (runningJob is not null)
            try { await runningJob; } catch (Exception) { }
        if (capabilityJob is not null)
            try { await capabilityJob; } catch (Exception) { }
    }

    private void RefreshLanguage()
    {
        var wasRebuilding = rebuilding;
        rebuilding = true;
        try
        {
            RefreshGalleryLanguage();
            BackText.Text = L("tools.allTools");
            SwitchToolButton.Content = L("tools.switchTool");
            LocalChipText.Text = L("tools.localChip");
            BenchNotice.Text = L("tools.localNotice");
            BenchThirdPartyButton.Content = L("tools.thirdParty");
            DropOverlayText.Text = L("tools.dropRelease");
            SettingsTitle.Text = L("tools.stepOptions");
            OutputFolderLabel.Text = L("tools.outputFolder");
            ClearInputButton.Content = L("tools.clear");
            LyricsInput.PlaceholderText = L("tools.lyricsPlaceholder");
            AutomationPropertiesName(LyricsInput, L("tools.lyricsText"));
            LyricsOutput.Header = L("tools.editableResult");
            ChooseFolderButton.Content = L("tools.chooseFolder");
            ApplyButton.Content = L("tools.applyRename");
            ExportCueButton.Content = L("tools.exportTracks");
            CancelButton.Content = L("tools.cancel");
            CheckComponentButton.Content = L("tools.checkComponent");
            RawDetails.Header = L("tools.technicalDetails");
            RawDetails.Visibility = EngineeringDetails.Visible ? Visibility.Visible : Visibility.Collapsed;
            RebuildSwitchMenu();
            RefreshPublishedFiles();
            RefreshToolPanel();
        }
        finally { rebuilding = wasRebuilding; }
        RefreshActions();
        RefreshStatus();
        if (result is not null) RenderResult(result, resultTool!);
    }

    private static void AutomationPropertiesName(DependencyObject element, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(element, name);

    // The caller suppresses option/input callbacks while this separate panel is replaced.
    private void RefreshToolPanel()
    {
        var info = Info;
        BenchTool.Text = L($"tools.{tool}.name");
        ToolTitle.Text = L($"tools.{tool}.name");
        ToolDescription.Text = L($"tools.{tool}.description");
        ToolCategory.Text = L($"tools.category.{MusicToolsCatalog.CategoryId(info.Category)}");
        ToolFacts.Children.Clear();
        foreach (var fact in Facts(info)) ToolFacts.Children.Add(Fact(fact));
        PasteToggle.Content = L("tools.lyricsText");
        RebuildOptions();
        RefreshInputs();
    }

    private static IEnumerable<string> Facts(MusicToolInfo info)
    {
        yield return "tools.fact.local";
        if (info.PreviewsFirst) yield return "tools.fact.previewFirst";
        if (info.MultipleFiles) yield return "tools.fact.batch";
        yield return info.NeedsOutputFolder || info.AcceptsText ? "tools.fact.newFiles" : info.Id == "filename-normalizer" ? "tools.fact.renames" : "tools.fact.readOnly";
    }

    private UIElement Fact(string key)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new FontIcon { Glyph = "", FontSize = 12, Foreground = Brush("ToolOkBrush"), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = L(key), FontSize = 13, Foreground = Brush("ToolSubtleBrush"), VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    // A theme brush read in code is the Windows theme's, not the one chosen in Settings, so code-built
    // content shares one brush per colour from this page's own dictionaries, recoloured when the theme changes.
    private readonly Dictionary<string, Microsoft.UI.Xaml.Media.SolidColorBrush> palette = new(StringComparer.Ordinal);
    private static readonly Windows.UI.ViewManagement.AccessibilitySettings accessibility = new();

    private Microsoft.UI.Xaml.Media.Brush Brush(string key)
    {
        if (!palette.TryGetValue(key, out var brush)) palette.Add(key, brush = new Microsoft.UI.Xaml.Media.SolidColorBrush(ThemeColor(key)));
        return brush;
    }

    private Windows.UI.Color ThemeColor(string key)
    {
        var theme = accessibility.HighContrast ? "HighContrast" : ActualTheme == ElementTheme.Light ? "Light" : "Default";
        return ((Microsoft.UI.Xaml.Media.SolidColorBrush)((ResourceDictionary)Resources.ThemeDictionaries[theme])[key]).Color;
    }

    private void Recolor()
    {
        foreach (var (key, brush) in palette) brush.Color = ThemeColor(key);
    }

    private Style StyleOf(string key) => (Style)Resources[key];

    private void RebuildOptions()
    {
        OptionsPanel.Children.Clear();
        switch (tool)
        {
            case "lrc-offset":
                var offset = Number("tools.offsetMs", offsetMs, -3600000, 3600000, 100);
                offset.ValueChanged += (_, _) => { if (rebuilding) return; offsetMs = offset.Value; InvalidateInputs(); };
                OptionsPanel.Children.Add(offset);
                // Quick nudges, as the lyric is usually off by a beat or two.
                var nudges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                foreach (var step in new[] { -500, -100, 100, 500 })
                {
                    var nudge = new Button
                    {
                        Style = StyleOf("ToolGhostButton"), MinHeight = 32, Padding = new Thickness(12, 0, 12, 0), FontSize = 13,
                        Content = (step > 0 ? "+" : "−") + Math.Abs(step).ToString(Localization.Culture) + " ms",
                    };
                    nudge.Click += (_, _) => offset.Value = Math.Clamp((double.IsFinite(offset.Value) ? offset.Value : 0) + step, offset.Minimum, offset.Maximum);
                    nudges.Children.Add(nudge);
                }
                OptionsPanel.Children.Add(nudges);
                var clamp = new CheckBox { Content = L("tools.clampNegative"), IsChecked = clampNegative };
                clamp.Click += (_, _) => { clampNegative = clamp.IsChecked == true; InvalidateInputs(); };
                OptionsPanel.Children.Add(clamp);
                break;
            case "lrc-to-srt":
                var tail = Number("tools.tailSeconds", tailSeconds, 0.1, 60, 0.5);
                tail.ValueChanged += (_, _) => { if (rebuilding) return; tailSeconds = tail.Value; InvalidateInputs(); };
                OptionsPanel.Children.Add(tail);
                break;
            case "srt-to-lrc":
                var multiline = new CheckBox { Content = L("tools.preserveMultiline"), IsChecked = preserveMultiline };
                multiline.Click += (_, _) => { preserveMultiline = multiline.IsChecked == true; InvalidateInputs(); };
                OptionsPanel.Children.Add(multiline);
                break;
            case "filename-normalizer":
                var template = new TextBox { Header = L("tools.template"), Text = filenameTemplate };
                template.TextChanged += (_, _) => { if (rebuilding) return; filenameTemplate = template.Text; InvalidateInputs(); };
                OptionsPanel.Children.Add(template);
                // The fields, inserted where the caret is.
                var fields = new ToolWrapPanel();
                foreach (var field in new[] { "{artist}", "{title}", "{album}", "{track}" })
                {
                    var insert = new Button { Style = StyleOf("ToolGhostButton"), MinHeight = 30, Padding = new Thickness(12, 0, 12, 0), FontSize = 13, Content = field };
                    insert.Click += (_, _) =>
                    {
                        var at = Math.Clamp(template.SelectionStart, 0, template.Text.Length);
                        template.Text = template.Text.Remove(at, Math.Min(template.SelectionLength, template.Text.Length - at)).Insert(at, field);
                        template.SelectionStart = at + field.Length;
                        template.Focus(FocusState.Programmatic);
                    };
                    fields.Children.Add(insert);
                }
                OptionsPanel.Children.Add(fields);
                OptionsPanel.Children.Add(Note(L("tools.templateHelp")));
                OptionsPanel.Children.Add(Note(L("tools.renameNotice")));
                break;
            case "cue-splitter":
            case "audio-converter":
                var formatPanel = new StackPanel { Spacing = 8 };
                formatPanel.Children.Add(new TextBlock { Text = L("tools.format"), FontSize = 14 });
                var chips = new ToolWrapPanel();
                foreach (var item in Formats)
                {
                    var chip = new ToggleButton { Style = StyleOf("ToolChip"), Content = item.ToUpperInvariant(), Tag = item, IsChecked = item == format, MinWidth = 56 };
                    chip.Click += (_, _) =>
                    {
                        if (rebuilding) return;
                        format = item;
                        foreach (var other in chips.Children.OfType<ToggleButton>()) other.IsChecked = (string)other.Tag == format;
                        InvalidateInputs();
                    };
                    chips.Children.Add(chip);
                }
                formatPanel.Children.Add(chips);
                OptionsPanel.Children.Add(formatPanel);
                if (tool == "audio-converter")
                {
                    var bitrate = Number("tools.bitrate", bitrateKbps, 32, 512, 16);
                    bitrate.ValueChanged += (_, _) => { if (rebuilding) return; bitrateKbps = bitrate.Value; InvalidateInputs(); };
                    OptionsPanel.Children.Add(bitrate);
                    OptionsPanel.Children.Add(Note(L("tools.bitrateHelp")));
                }
                OptionsPanel.Children.Add(Note(L("tools.newFilesNotice")));
                break;
        }
    }

    private static NumberBox Number(string header, double value, double minimum, double maximum, double step)
    {
        var number = new NumberBox
        {
            Header = L(header), Minimum = minimum, Maximum = maximum, SmallChange = step,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        // Establish the bounds before assigning a value; NaN is NumberBox's empty state.
        number.Value = double.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : double.NaN;
        return number;
    }

    private TextBlock Note(string text) => new() { Text = text, Style = StyleOf("ToolNote"), IsTextSelectionEnabled = true };

    /// <summary>Opens a tool's workbench. Another tool starts afresh; the same one keeps its files and result.</summary>
    private void OpenTool(string id)
    {
        if (tool != id)
        {
            PreviewLog.Write($"music tools: switching {tool} -> {id}");
            tool = id;
            paths = [];
            pasteOpen = false;
            rebuilding = true;
            try { LyricsInput.Text = ""; }
            finally { rebuilding = false; }
            InvalidateInputs();
            rebuilding = true;
            try { RefreshToolPanel(); }
            finally { rebuilding = false; }
            RefreshActions();
            PreviewLog.Write($"music tools: switched to {id}");
        }
        DemoStage.Scene = ToolDoodles.Demo(id);
        ToolGlyph.Scene = ToolDoodles.Glyph(id);
        ShowWorkbench(true);
    }

    private void ShowWorkbench(bool show)
    {
        inWorkbench = show;
        GalleryPanel.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        WorkbenchPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SuspendStages();
        Scroller.ChangeView(null, 0, null, true);
        if (show) BackButton.Focus(FocusState.Programmatic);
    }

    internal bool TryNavigateBack()
    {
        if (!inWorkbench) return false;
        BackClick(this, new RoutedEventArgs());
        return true;
    }

    private void BackClick(object sender, RoutedEventArgs args)
    {
        ShowWorkbench(false);
        if (cards.FirstOrDefault(card => card.Tool.Id == tool) is { } card && card.Button.Visibility == Visibility.Visible)
            card.Button.Focus(FocusState.Programmatic);
    }

    private void SuspendStages()
    {
        var hidden = Visibility != Visibility.Visible;
        foreach (var stage in GalleryStages()) stage.Suspended = hidden || inWorkbench;
        foreach (var stage in new[] { DemoStage, ToolGlyph, OverlayPaper }) stage.Suspended = hidden || !inWorkbench;
    }

    private void RebuildSwitchMenu()
    {
        SwitchToolMenu.Items.Clear();
        foreach (var category in MusicToolsCatalog.Categories)
        {
            if (SwitchToolMenu.Items.Count > 0) SwitchToolMenu.Items.Add(new MenuFlyoutSeparator());
            SwitchToolMenu.Items.Add(new MenuFlyoutItem { Text = L($"tools.category.{MusicToolsCatalog.CategoryId(category)}"), IsEnabled = false });
            foreach (var info in MusicToolsCatalog.All.Where(item => item.Category == category))
            {
                var item = new ToggleMenuFlyoutItem { Text = L($"tools.{info.Id}.name"), IsChecked = info.Id == tool, Tag = info.Id };
                item.Click += (_, _) => OpenTool(info.Id);
                SwitchToolMenu.Items.Add(item);
            }
        }
    }

    private void RefreshInputs()
    {
        var info = Info;
        var hasFiles = paths.Length > 0;
        var hasText = IsLyrics && !string.IsNullOrEmpty(LyricsInput.Text);
        DropTitle.Text = hasText ? L("tools.lyricsPasted") : L(info.Input switch
        {
            MusicToolInput.Lyrics => "tools.drop.lyrics",
            MusicToolInput.Subtitles => "tools.drop.subtitles",
            MusicToolInput.Cue => "tools.drop.cue",
            _ => info.MultipleFiles ? "tools.drop.audioMany" : "tools.drop.audio",
        });
        DropTitle.Visibility = hasFiles ? Visibility.Collapsed : Visibility.Visible;
        ChooseFilesText.Text = L(hasFiles ? "tools.changeFile" : IsLyrics ? "tools.chooseLyrics" : tool == "cue-splitter" ? "tools.chooseCue" : "tools.chooseAudio");
        ChooseInputFolderText.Text = L("tools.chooseInputFolder");
        ChooseInputFolderButton.Visibility = info.MultipleFiles ? Visibility.Visible : Visibility.Collapsed;
        ClearInputButton.Visibility = hasFiles || hasText ? Visibility.Visible : Visibility.Collapsed;
        DropHint.Text = AcceptsText(info);
        DropHint.Visibility = hasFiles ? Visibility.Collapsed : Visibility.Visible;
        PasteToggle.Visibility = IsLyrics && !hasFiles && !hasText && !pasteOpen ? Visibility.Visible : Visibility.Collapsed;
        LyricsInput.Visibility = IsLyrics && (pasteOpen || hasText) ? Visibility.Visible : Visibility.Collapsed;
        RebuildFileList();
        OutputFolderPanel.Visibility = IsExport ? Visibility.Visible : Visibility.Collapsed;
        SettingsSection.Visibility = IsExport || OptionsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedFolder.Text = outputFolder ?? L("tools.noFolder");
        ToolTipService.SetToolTip(SelectedFolder, outputFolder);
        LayoutDropZone();
    }

    private static string AcceptsText(MusicToolInfo info)
    {
        var accepts = L(info.Input switch
        {
            MusicToolInput.Lyrics => "tools.accepts.lyrics",
            MusicToolInput.Subtitles => "tools.accepts.subtitles",
            MusicToolInput.Cue => "tools.accepts.cue",
            _ => "tools.accepts.audio",
        });
        return info.MultipleFiles ? accepts + " · " + L("tools.accepts.several") : accepts;
    }

    private void RebuildFileList()
    {
        FileList.Children.Clear();
        const int shown = 4;
        foreach (var path in paths.Take(shown))
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new FontIcon { Glyph = IsLyrics ? "" : "", FontSize = 16, Foreground = Brush("ToolWarmBrush"), VerticalAlignment = VerticalAlignment.Center };
            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(new TextBlock { Text = Path.GetFileName(path), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, Foreground = Brush("ToolInkBrush") });
            names.Children.Add(new TextBlock { Text = Path.GetDirectoryName(path) ?? "", FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, Foreground = Brush("ToolSubtleBrush") });
            ToolTipService.SetToolTip(names, path);
            var remove = new Button { Style = (Style)Application.Current.Resources["QuietButtonStyle"], Padding = new Thickness(6), Content = new FontIcon { Glyph = "", FontSize = 11 }, IsEnabled = !busy, VerticalAlignment = VerticalAlignment.Center };
            AutomationPropertiesName(remove, F("tools.removeFile", ("name", Path.GetFileName(path))));
            ToolTipService.SetToolTip(remove, L("tools.remove"));
            remove.Click += (_, _) =>
            {
                if (busy) return;
                paths = paths.Where(item => !string.Equals(item, path, StringComparison.OrdinalIgnoreCase)).ToArray();
                InvalidateInputs();
            };
            Grid.SetColumn(names, 1);
            Grid.SetColumn(remove, 2);
            row.Children.Add(icon);
            row.Children.Add(names);
            row.Children.Add(remove);
            FileList.Children.Add(row);
        }
        if (paths.Length > shown)
            FileList.Children.Add(Note(F("tools.moreFiles", ("count", (paths.Length - shown).ToString("N0", Localization.Culture)))));
        FileList.Visibility = paths.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // The drop area holds the demo on the left with the actions beside it, or the demo above them when narrow.
    private void LayoutDropZone()
    {
        var width = DropZone.ActualWidth;
        if (width <= 0) return;
        var filled = paths.Length > 0 || IsLyrics && !string.IsNullOrEmpty(LyricsInput.Text);
        if (width >= 640)
        {
            // The zone grows with a long file list; the demo keeps to the top of it.
            var height = filled ? 184.0 : 248.0;
            var demoWidth = Math.Floor(Math.Min(width * 0.48, (height - 40) * 16 / 9));
            DropZone.Height = double.NaN;
            DropZone.MinHeight = height;
            DemoColumn.Width = new GridLength(demoWidth);
            DemoRow.Height = new GridLength(0);
            Grid.SetRow(DropText, 1);
            Grid.SetColumn(DropText, 1);
            DropText.Padding = new Thickness(24, 0, 0, 0);
            DemoStage.CoreArea = new Windows.Foundation.Rect(24, 20, demoWidth, height - 40);
        }
        else
        {
            var demoHeight = Math.Floor(Math.Min(filled ? 120 : 180, (width - 48) * 9 / 16));
            DropZone.Height = double.NaN;
            DropZone.MinHeight = 0;
            DemoColumn.Width = new GridLength(0);
            DemoRow.Height = new GridLength(demoHeight + 16);
            Grid.SetRow(DropText, 1);
            Grid.SetColumn(DropText, 1);
            DropText.Padding = new Thickness(0, 0, 0, 4);
            DemoStage.CoreArea = new Windows.Foundation.Rect(24, 20, width - 48, demoHeight);
        }
    }

    private void InvalidateInputs()
    {
        if (rebuilding) return;
        revision++;
        jobCancellation?.Cancel();
        previewFingerprint = null;
        previewEntries = default;
        cuePreviewValid = false;
        result = null;
        resultTool = null;
        ResultCard.Visibility = Visibility.Collapsed;
        spectrumCanvas = null;
        SetStatus("tools.ready");
        RefreshInputs();
        RefreshActions();
    }

    private void InputTextChanged(object sender, TextChangedEventArgs args)
    {
        if (rebuilding) return;
        if (!string.IsNullOrEmpty(LyricsInput.Text)) paths = [];
        InvalidateInputs();
    }

    private void PasteToggleClick(object sender, RoutedEventArgs args)
    {
        pasteOpen = true;
        RefreshInputs();
        LyricsInput.Focus(FocusState.Programmatic);
    }

    private bool ValidParameters => tool switch
    {
        "lrc-offset" => double.IsFinite(offsetMs) && offsetMs == Math.Truncate(offsetMs),
        "lrc-to-srt" => double.IsFinite(tailSeconds) && tailSeconds >= 0.1,
        "filename-normalizer" => !string.IsNullOrWhiteSpace(filenameTemplate),
        "audio-converter" => double.IsFinite(bitrateKbps) && bitrateKbps == Math.Truncate(bitrateKbps),
        _ => true,
    };

    private void RefreshActions()
    {
        var available = workerReady && availableTools.Contains(tool);
        var encoderAvailable = encoderFormats.Contains(format);
        var previewCurrent = previewFingerprint is not null && previewFingerprint == MusicToolsProtocol.PreviewFingerprint(BuildRequest("preview"));
        RunButton.Content = L(Info.PreviewsFirst ? "tools.preview" : "tools.run");
        RunButton.IsEnabled = !busy && !checkingCapabilities && available && HasInput && ValidParameters &&
            (tool != "audio-converter" || encoderAvailable && outputFolder is not null);
        ApplyButton.Visibility = tool == "filename-normalizer" ? Visibility.Visible : Visibility.Collapsed;
        ApplyButton.IsEnabled = !busy && available && previewCurrent && ValidRenamePreview();
        ExportCueButton.Visibility = tool == "cue-splitter" ? Visibility.Visible : Visibility.Collapsed;
        ExportCueButton.IsEnabled = !busy && available && previewCurrent && cuePreviewValid && outputFolder is not null && encoderAvailable;
        // Once a preview is ready, its follow-up is the main action and the preview becomes the quiet one.
        var followUp = ApplyButton.IsEnabled || ExportCueButton.IsEnabled;
        var runStyle = StyleOf(followUp ? "ToolGhostButton" : "ToolPillButton");
        if (!ReferenceEquals(RunButton.Style, runStyle)) RunButton.Style = runStyle;
        // The shortcut names what it will do, the same choice RunAcceleratorInvoked makes.
        RunHintText.Text = (string)(ApplyButton.Visibility == Visibility.Visible && ApplyButton.IsEnabled ? ApplyButton.Content
            : ExportCueButton.Visibility == Visibility.Visible && ExportCueButton.IsEnabled ? ExportCueButton.Content : RunButton.Content);
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = busy && jobCancellation?.IsCancellationRequested != true;
        ChooseFilesButton.IsEnabled = !busy;
        ChooseInputFolderButton.IsEnabled = !busy;
        ClearInputButton.IsEnabled = !busy && (paths.Length > 0 || LyricsInput.Text.Length > 0);
        ChooseFolderButton.IsEnabled = !busy;
        LyricsInput.IsEnabled = !busy;
        SetEnabled(OptionsPanel, !busy);
        foreach (var remove in FileList.Children.OfType<Grid>().SelectMany(row => row.Children.OfType<Button>())) remove.IsEnabled = !busy;
        SaveResultButton.IsEnabled = !busy && result is not null;
        CheckComponentButton.IsEnabled = !busy && !checkingCapabilities;
        var message = checkingCapabilities ? L("tools.checkingComponent")
            : !workerReady ? F("tools.componentMissing", ("reason", capabilityError ?? L("tools.componentInstall")))
            // The worker's reason is English only; the page gives its own.
            : IsExport && !encoderAvailable ? F("tools.encoderUnavailable", ("format", format.ToUpperInvariant()), ("reason", L("tools.encoderMissing")))
            : !available ? L("tools.toolUnavailable") : "";
        ComponentNotice.Message = message;
        ComponentNotice.IsOpen = message.Length > 0;
        RefreshSteps();
    }

    private static void SetEnabled(Panel panel, bool enabled)
    {
        foreach (var child in panel.Children)
        {
            if (child is Control control) control.IsEnabled = enabled;
            else if (child is Panel inner) SetEnabled(inner, enabled);
        }
    }

    // Choose files, set it up, read the result: the current step in warm, done ones ticked.
    private void RefreshSteps()
    {
        var current = !HasInput ? 0 : result is null ? 1 : 2;
        string[] labels = [L("tools.stepFiles"), L("tools.stepOptions"), L("tools.result")];
        Steps.Children.Clear();
        for (var i = 0; i < labels.Length; i++)
        {
            var done = i < current;
            var now = i == current;
            var mark = new Border
            {
                Width = 20, Height = 20, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
                BorderBrush = Brush(now ? "ToolWarmBrush" : done ? "ToolSubtleBrush" : "ToolLineBrush"),
                Background = now ? Brush("ToolWarmBrush") : null,
                Child = done
                    ? new FontIcon { Glyph = "", FontSize = 10, Foreground = Brush("ToolInkBrush") }
                    : new TextBlock
                    {
                        Text = (i + 1).ToString(Localization.Culture), FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                        Foreground = now ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White) : Brush("ToolSubtleBrush"),
                    },
            };
            var step = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(0, 14, 0, 12),
                BorderThickness = new Thickness(0, 0, 0, 2), BorderBrush = now ? Brush("ToolWarmBrush") : null,
            };
            step.Children.Add(mark);
            step.Children.Add(new TextBlock
            {
                Text = labels[i], FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                FontWeight = now ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = Brush(now ? "ToolWarmBrush" : done ? "ToolInkBrush" : "ToolSubtleBrush"),
            });
            if (now) Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(step, L("tools.stepCurrent"));
            Steps.Children.Add(step);
        }
    }

    private bool ValidRenamePreview()
    {
        if (previewEntries.ValueKind != JsonValueKind.Array || previewEntries.GetArrayLength() == 0) return false;
        return previewEntries.EnumerateArray().All(entry => String(entry, "source") is { Length: > 0 } &&
            String(entry, "target") is { Length: > 0 } && string.IsNullOrEmpty(String(entry, "error")));
    }

    private MusicToolRequest BuildRequest(string operation)
    {
        object options = tool switch
        {
            "lrc-offset" => new { offsetMs = double.IsFinite(offsetMs) ? (long)offsetMs : 0, clampNegative },
            "lrc-to-srt" => new { tailDurationMs = double.IsFinite(tailSeconds) ? (long)Math.Round(tailSeconds * 1000) : 3000 },
            "srt-to-lrc" => new { preserveMultiline },
            "filename-normalizer" when operation == "apply" => new { entries = previewEntries },
            "filename-normalizer" => new { template = filenameTemplate },
            "cue-splitter" => new { format },
            "audio-converter" => new { format, bitrateKbps = double.IsFinite(bitrateKbps) ? (int)bitrateKbps : 192 },
            _ => new { },
        };
        return new MusicToolRequest
        {
            Tool = tool, Operation = operation, Paths = paths.ToArray(),
            Text = IsLyrics && !string.IsNullOrWhiteSpace(LyricsInput.Text) ? LyricsInput.Text : null,
            Options = JsonSerializer.SerializeToElement(options), OutputPath = IsExport ? outputFolder : null,
        };
    }

    private async void ChooseFilesClick(object sender, RoutedEventArgs args)
    {
        try
        {
            var info = Info;
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            foreach (var extension in info.Extensions) picker.FileTypeFilter.Add(extension);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, PickerHost.MainWindowHandle);
            var scope = revision;
            string[] selected;
            if (info.MultipleFiles) selected = (await picker.PickMultipleFilesAsync()).Select(file => file.Path).ToArray();
            else { var file = await picker.PickSingleFileAsync(); selected = file is null ? [] : [file.Path]; }
            if (selected.Length == 0 || scope != revision) return;
            UseFiles(selected);
        }
        catch (Exception error) { SetStatus("tools.failed", UserReason(error)); }
    }

    private void UseFiles(string[] selected)
    {
        foreach (var path in selected) MusicToolsProtocol.ValidateLocalPath(path);
        paths = selected.Distinct(StringComparer.OrdinalIgnoreCase).Take(Info.MultipleFiles ? 1000 : 1).ToArray();
        pasteOpen = false;
        rebuilding = true; LyricsInput.Text = ""; rebuilding = false;
        InvalidateInputs();
    }

    private void ClearInputClick(object sender, RoutedEventArgs args)
    {
        paths = []; pasteOpen = false; rebuilding = true; LyricsInput.Text = ""; rebuilding = false; InvalidateInputs();
    }

    private async void ChooseInputFolderClick(object sender, RoutedEventArgs args)
    {
        if (busy || !Info.MultipleFiles) return;
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, PickerHost.MainWindowHandle);
            var scope = revision;
            var info = Info;
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || scope != revision || busy) return;
            var selected = await ExpandInputFoldersAsync(info, new[] { folder.Path }, paths);
            if (scope != revision || busy) return;
            if (selected.Length == 0) { SetStatus("tools.dropRejected", AcceptsText(info)); return; }
            UseFiles(selected);
        }
        catch (Exception error) { SetStatus("tools.failed", UserReason(error)); }
    }

    private static Task<string[]> ExpandInputFoldersAsync(MusicToolInfo info, IEnumerable<string> folders, IEnumerable<string> selected)
    {
        var roots = folders.ToArray();
        var existing = selected.Where(info.Accepts).Distinct(StringComparer.OrdinalIgnoreCase).Take(1000).ToArray();
        return Task.Run(() =>
        {
            var files = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                AttributesToSkip = System.IO.FileAttributes.ReparsePoint | System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System };
            foreach (var root in roots)
            {
                if (files.Count >= 1000) break;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root) ||
                    (File.GetAttributes(root) & (System.IO.FileAttributes.ReparsePoint | System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System)) != 0) continue;
                foreach (var path in Directory.EnumerateFiles(root, "*", options))
                {
                    if (info.Accepts(path)) files.Add(path);
                    if (files.Count >= 1000) break;
                }
            }
            return files.ToArray();
        });
    }

    // ── Dropping files on the workbench ─────────────────────────────────────

    private bool CanDrop(DataPackageView data) => !busy &&
        (data.Contains(StandardDataFormats.StorageItems) || IsLyrics && data.Contains(StandardDataFormats.Text));

    private void BenchDragOver(object sender, DragEventArgs args)
    {
        if (!CanDrop(args.DataView)) { args.AcceptedOperation = DataPackageOperation.None; return; }
        args.AcceptedOperation = DataPackageOperation.Copy;
        args.DragUIOverride.Caption = L("tools.dropRelease");
        args.DragUIOverride.IsGlyphVisible = false;
        DropOverlay.Visibility = Visibility.Visible;
        OverlayPaper.Scene ??= ToolDoodles.Paper;
    }

    private void BenchDragLeave(object sender, DragEventArgs args) => DropOverlay.Visibility = Visibility.Collapsed;

    private async void BenchDrop(object sender, DragEventArgs args)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (!CanDrop(args.DataView)) return;
        var deferral = args.GetDeferral();
        var scope = revision;
        try
        {
            if (args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                var items = await args.DataView.GetStorageItemsAsync();
                if (scope != revision || busy) return;
                var info = Info;
                var (accepted, _) = MusicToolsCatalog.TakeDropped(info, items.OfType<StorageFile>().Select(file => file.Path).Where(path => path.Length > 0));
                if (info.MultipleFiles && items.OfType<StorageFolder>().Any())
                    accepted = await ExpandInputFoldersAsync(info, items.OfType<StorageFolder>().Select(folder => folder.Path), paths.Concat(accepted));
                if (scope != revision || busy) return;
                if (accepted.Length == 0) { SetStatus("tools.dropRejected", AcceptsText(Info)); return; }
                UseFiles(accepted);
            }
            else
            {
                var text = await args.DataView.GetTextAsync();
                if (scope != revision || busy || string.IsNullOrWhiteSpace(text)) return;
                paths = [];
                pasteOpen = true;
                LyricsInput.Text = text;
            }
        }
        catch (Exception error) { SetStatus("tools.failed", UserReason(error)); }
        finally { deferral.Complete(); }
    }

    private async void ChooseFolderClick(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, PickerHost.MainWindowHandle);
            var scope = revision;
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || scope != revision) return;
            MusicToolsProtocol.ValidateLocalPath(folder.Path);
            outputFolder = folder.Path;
            InvalidateInputs();
        }
        catch (Exception error) { SetStatus("tools.failed", UserReason(error)); }
    }

    // Ctrl+Enter presses the step's main action: the follow-up of a preview once there is one.
    private void RunAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!inWorkbench || Visibility != Visibility.Visible) return;
        args.Handled = true;
        if (ApplyButton.Visibility == Visibility.Visible && ApplyButton.IsEnabled) ApplyClick(ApplyButton, new RoutedEventArgs());
        else if (ExportCueButton.Visibility == Visibility.Visible && ExportCueButton.IsEnabled) ExportCueClick(ExportCueButton, new RoutedEventArgs());
        else if (RunButton.IsEnabled) RunClick(RunButton, new RoutedEventArgs());
    }

    private async void RunClick(object sender, RoutedEventArgs args)
    {
        if (!RunButton.IsEnabled) return;
        var operation = Info.PreviewsFirst ? "preview" : "run";
        runningJob = RunJobAsync(operation);
        await runningJob;
    }

    private async void ApplyClick(object sender, RoutedEventArgs args)
    {
        if (!ApplyButton.IsEnabled) return;
        runningJob = RunJobAsync("apply"); await runningJob;
    }

    private async void ExportCueClick(object sender, RoutedEventArgs args)
    {
        if (!ExportCueButton.IsEnabled) return;
        runningJob = RunJobAsync("run"); await runningJob;
    }

    private async Task RunJobAsync(string operation)
    {
        if (busy) return;
        var request = BuildRequest(operation);
        var inputFingerprint = MusicToolsProtocol.PreviewFingerprint(BuildRequest("preview"));
        if (operation == "apply" || tool == "cue-splitter" && operation == "run")
            if (previewFingerprint != inputFingerprint) { InvalidateInputs(); return; }
        var scope = ++revision;
        var thisTool = tool;
        using var cancellation = new CancellationTokenSource();
        jobCancellation = cancellation;
        busy = true;
        result = null; resultTool = null;
        previewFingerprint = null;
        ResultCard.Visibility = Visibility.Collapsed;
        JobProgress.Visibility = Visibility.Visible;
        JobProgress.IsIndeterminate = true;
        JobProgress.Value = 0;
        SetStatus("tools.running");
        RefreshActions();
        try
        {
            var progress = new Progress<MusicToolProgress>(update =>
            {
                if (scope != revision || cancellation.IsCancellationRequested) return;
                JobProgress.IsIndeterminate = update.Fraction is null;
                if (update.Fraction is double fraction) JobProgress.Value = fraction;
                // The worker phase is supplementary text; percentage always comes from measured work.
                JobStatus.Text = update.Fraction is double value
                    ? F("tools.progress", ("percent", value.ToString("P0", Localization.Culture))) : L("tools.running");
            });
            var completed = await client.RunAsync(request, progress, cancellation.Token);
            if (scope != revision || cancellation.IsCancellationRequested) return;
            result = completed; resultTool = thisTool;
            if (operation == "preview")
            {
                previewFingerprint = inputFingerprint;
                if (completed.Data.TryGetProperty("entries", out var entries)) previewEntries = entries.Clone();
                cuePreviewValid = completed.Data.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array && tracks.GetArrayLength() > 0;
            }
            else { previewEntries = default; cuePreviewValid = false; }
            if (thisTool == "filename-normalizer" && operation == "apply" && completed.Data.TryGetProperty("entries", out var renamed))
            {
                var targets = renamed.EnumerateArray().Where(entry => String(entry, "status") is "renamed" or "unchanged")
                    .ToDictionary(entry => String(entry, "source") ?? "", entry => String(entry, "target") ?? "", StringComparer.OrdinalIgnoreCase);
                paths = paths.Select(path => targets.TryGetValue(path, out var target) && target.Length > 0 ? target : path).ToArray();
                RefreshInputs();
            }
            RenderResult(completed, thisTool);
            var hasFailures = Numeric(completed.Data, "failureCount") is double failed && failed > 0;
            SetStatus(operation == "preview" ? "tools.previewReady" : hasFailures ? "tools.completedWithIssues" : "tools.completed");
        }
        catch (OperationCanceledException error)
        {
            if (error is MusicToolsCancelledException partial) RememberPublishedFiles(partial.Completed);
            if (scope == revision)
            {
                if (error is MusicToolsCancelledException cancelled) RenderPartial(cancelled.Completed, thisTool);
                SetStatus(error is MusicToolsCancelledException { ForceTerminated: true } ? "tools.cancelledForced" : "tools.cancelled");
            }
        }
        catch (Exception error)
        {
            if (error is MusicToolsException partial) RememberPublishedFiles(partial.Completed);
            if (scope == revision)
            {
                if (error is MusicToolsException problem) RenderPartial(problem.Completed, thisTool);
                SetStatus("tools.failed", UserReason(error));
            }
        }
        finally
        {
            if (ReferenceEquals(jobCancellation, cancellation))
            {
                jobCancellation = null; busy = false;
                JobProgress.Visibility = Visibility.Collapsed;
                RefreshActions();
            }
        }
    }

    private void CancelClick(object sender, RoutedEventArgs args)
    {
        if (!busy) return;
        jobCancellation?.Cancel(); SetStatus("tools.cancelling"); RefreshActions();
    }

    private async void CheckComponentClick(object sender, RoutedEventArgs args)
    { capabilityJob = CheckCapabilitiesAsync(); await capabilityJob; }

    private async void ThirdPartyClick(object sender, RoutedEventArgs args)
    {
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(Path.Combine(AppContext.BaseDirectory, "licenses", "music-tools"));
            if (!await Windows.System.Launcher.LaunchFolderAsync(folder)) SetStatus("tools.failed", L("tools.fileError"));
        }
        catch (Exception error) { SetStatus("tools.failed", UserReason(error)); }
    }

    private async Task CheckCapabilitiesAsync()
    {
        if (checkingCapabilities || busy) return;
        checkingCapabilities = true;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        capabilityCancellation = cancellation;
        RefreshActions();
        try
        {
            var capabilities = await client.RunAsync(new MusicToolRequest { Tool = "capabilities" }, cancellationToken: cancellation.Token);
            availableTools = capabilities.Data.GetProperty("tools").EnumerateArray().Select(value => value.GetString()!).Where(value => value is not null).ToHashSet(StringComparer.Ordinal);
            var encoder = capabilities.Data.GetProperty("encoder");
            encoderFormats = encoder.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array
                ? formats.EnumerateArray().Select(value => value.GetString()!).Where(value => value is not null).ToHashSet(StringComparer.Ordinal) : [];
            if (!encoder.TryGetProperty("available", out var available) || available.ValueKind != JsonValueKind.True) encoderFormats.Clear();
            workerReady = true; capabilityError = null;
        }
        catch (Exception error) { workerReady = false; capabilityError = UserReason(error); encoderFormats.Clear(); }
        finally
        {
            capabilityCancellation = null; checkingCapabilities = false; capabilitiesChecked = true; RefreshActions();
        }
    }

    private void SetStatus(string key, string? reason = null) { statusKey = key; statusReason = reason; RefreshStatus(); }
    private void RefreshStatus() => JobStatus.Text = statusReason is null ? L(statusKey) : F(statusKey, ("reason", statusReason));
    private static string UserReason(Exception error) => error switch
    {
        MusicToolsException { Code: "worker_missing" } => L("tools.componentInstall"),
        MusicToolsException { Code: "encoder_missing" or "encoder_unavailable" } => L("tools.encoderMissing"),
        MusicToolsException { Code: "destination_exists" } => L("tools.destinationExists"),
        MusicToolsException { Code: "local_path_required" } => L("tools.localPathRequired"),
        MusicToolsException { Code: "access_denied" } or UnauthorizedAccessException => L("tools.accessDenied"),
        MusicToolsException { Code: "file_not_found" or "io_error" } or IOException => L("tools.fileError"),
        MusicToolsException { Code: "cancelled" } or OperationCanceledException => L("tools.cancelled"),
        MusicToolsException problem when EngineeringDetails.Visible => problem.Message,
        _ => L("tools.unexpectedError"),
    };

    private void PageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var width = args.NewSize.Width;
        LayoutGallery(width);
        // The hint is for keyboards on wide windows; narrow ones keep the actions on one line.
        RunHint.Visibility = width >= 720 ? Visibility.Visible : Visibility.Collapsed;
        ActionButtons.Orientation = width >= 480 ? Orientation.Horizontal : Orientation.Vertical;
        ToolScrap.Visibility = width >= 600 ? Visibility.Visible : Visibility.Collapsed;
        LayoutDropZone();
    }

    private async void SaveResultClick(object sender, RoutedEventArgs args)
    {
        if (result is null) return;
        var scope = revision;
        var savedTool = resultTool;
        var text = result.Text is not null ? LyricsOutput.Text : JsonSerializer.Serialize(result, new JsonSerializerOptions(MusicToolsProtocol.JsonOptions) { WriteIndented = true });
        try
        {
            var extension = result.Text is null ? ".json" : savedTool == "lrc-to-srt" ? ".srt" : ".lrc";
            var destination = MusicToolsSavePicker.PickNewFile(L("tools.saveResult"),
                L(result.Text is null ? "tools.jsonFile" : "tools.lyricsFile"), extension, savedTool ?? "music-tool");
            if (destination is null || scope != revision) return;
            await MusicToolsExport.WriteNewAsync(destination, Encoding.UTF8.GetBytes(text));
            if (scope == revision) SetStatus("tools.saved");
        }
        catch (Exception error) { if (scope == revision) SetStatus("tools.failed", UserReason(error)); }
    }

    private static string? String(JsonElement parent, string key) => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var value)
        ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? value.ToString() : null : null;
    private static double? Numeric(JsonElement parent, string key) => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}
