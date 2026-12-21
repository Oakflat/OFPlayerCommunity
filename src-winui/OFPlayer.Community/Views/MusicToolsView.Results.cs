using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OFPlayer.WinUI.Core.MusicTools;
using OFPlayer_WinUI.Services;
using Windows.Foundation;

namespace OFPlayer_WinUI.Views;

public sealed partial class MusicToolsView
{
    private const string TilesTag = "tiles";

    private void RememberPublishedFiles(MusicToolCompletedItem[] completed)
    {
        if (completed.Length == 0) return;
        publishedFiles.AddRange(completed);
        RefreshPublishedFiles();
        PublishedFilesNotice.IsOpen = true;
    }

    private void RefreshPublishedFiles()
    {
        PublishedFilesNotice.Title = L("tools.partialResult");
        PublishedFilesNotice.Message = L("tools.partialNotice") + "\n" + string.Join("\n", publishedFiles.Select(item => item.Target).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private void RenderPartial(MusicToolCompletedItem[] completed, string completedTool)
    {
        if (completed.Length == 0) return;
        var entries = completed.Select(item => new { source = item.Source, target = item.Target }).ToArray();
        result = new MusicToolResult
        {
            Summary = L("tools.partialResult"), Data = JsonSerializer.SerializeToElement(new { partial = true, entries, items = entries }),
            Outputs = completed.Select(item => JsonSerializer.SerializeToElement(item.Target)).ToArray(), Warnings = [L("tools.partialNotice")],
        };
        resultTool = completedTool;
        RenderResult(result, completedTool);
    }

    private void RenderResult(MusicToolResult completed, string completedTool)
    {
        ResultCard.Visibility = Visibility.Visible;
        ResultTitle.Text = L("tools.result");
        ResultSummary.Text = Headline(completed, completedTool);
        ResultDetails.Children.Clear();
        spectrumCanvas = null;
        LyricsOutput.Visibility = completed.Text is null ? Visibility.Collapsed : Visibility.Visible;
        // Language changes must not discard edits the user has made to the result.
        if (!ReferenceEquals(LyricsOutput.Tag, completed))
        {
            LyricsOutput.Text = completed.Text ?? "";
            LyricsOutput.Tag = completed;
        }
        SaveResultButton.Content = L(completed.Text is null ? "tools.saveReport" : "tools.saveLyrics");
        RawDetails.Visibility = EngineeringDetails.Visible ? Visibility.Visible : Visibility.Collapsed;
        RawResult.Text = EngineeringDetails.Visible
            ? JsonSerializer.Serialize(completed, new JsonSerializerOptions(MusicToolsProtocol.JsonOptions) { WriteIndented = true })
            : string.Empty;
        var data = completed.Data;
        switch (completedTool)
        {
            case "lrc-validator": RenderIssues(data); break;
            case "audio-metadata-viewer": RenderMetadata(data); break;
            case "filename-normalizer": RenderEntries(data, "entries"); break;
            case "cue-splitter":
                if (data.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array) RenderTracks(tracks);
                RenderEntries(data, "entries");
                break;
            case "audio-converter": RenderEntries(data, "entries"); break;
            case "loudness-scanner": RenderLoudness(data); break;
            case "spectrum-viewer": RenderSpectrum(data); break;
            case "lossless-detector":
                ResultDetails.Children.Add(Note(L("tools.provenanceNotice")));
                AddField("tools.confidence", Confidence(String(data, "confidence")));
                RenderMessages(data, "clues");
                RenderMessages(data, "limits");
                RenderSpectrum(data);
                break;
        }
        foreach (var warning in completed.Warnings)
            ResultDetails.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Message = warning });
        if (completed.Outputs.Length > 0)
        {
            ResultDetails.Children.Add(Heading(L("tools.outputs")));
            foreach (var output in completed.Outputs)
            {
                var path = output.ValueKind == JsonValueKind.String ? output.GetString() : String(output, "path") ?? String(output, "outputPath") ?? String(output, "target");
                if (path is not null) ResultDetails.Children.Add(FileRow(path));
            }
        }
        RefreshSteps();
    }

    // The worker's summary is English only, so the headline is said in the page's language from the
    // result itself. The worker's words remain for a result this page does not know how to read.
    private static string Headline(MusicToolResult completed, string completedTool)
    {
        var data = completed.Data;
        JsonElement? Items(string property) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var items) &&
            items.ValueKind == JsonValueKind.Array ? items : null;
        string Count(JsonElement items) => items.GetArrayLength().ToString("N0", Localization.Culture);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("partial", out _)) return L("tools.partialResult");
        if (Items("entries") is { } entries)
            return F("tools.itemResults", ("count", Count(entries)), ("failed", Failures(entries).ToString("N0", Localization.Culture)));
        switch (completedTool)
        {
            case "lrc-validator" when Items("issues") is { } issues:
                return issues.GetArrayLength() == 0 ? L("tools.noIssues") : F("tools.issuesCount", ("count", Count(issues)));
            case "cue-splitter" when Items("tracks") is { } tracks:
                return F("tools.tracksCount", ("count", Count(tracks)));
            case "lossless-detector" when String(data, "assessment") is { } assessment:
                return L(assessment == "current-codec-lossy" ? "tools.lossyCodec" : "tools.inconclusive");
            case "lrc-offset" or "lrc-to-srt" or "srt-to-lrc" or "audio-metadata-viewer" or "spectrum-viewer" or "loudness-scanner":
                return L($"tools.done.{completedTool}");
            default:
                return completed.Summary;
        }
    }

    private static int Failures(JsonElement entries) =>
        entries.EnumerateArray().Count(entry => !string.IsNullOrEmpty(String(entry, "error")) || String(entry, "status") == "failed");

    private TextBlock Heading(string text) => new()
    {
        Text = text, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        Foreground = Brush("ToolInkBrush"), Margin = new Thickness(0, 8, 0, 0),
    };

    // Facts sit side by side as tiles on paper, like the website's stat cards.
    private void AddField(string key, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (ResultDetails.Children.LastOrDefault() is not ToolWrapPanel { Tag: TilesTag } tiles)
        {
            tiles = new ToolWrapPanel { Tag = TilesTag, HorizontalSpacing = 8, VerticalSpacing = 8 };
            ResultDetails.Children.Add(tiles);
        }
        var content = new StackPanel { Spacing = 2, MaxWidth = 360 };
        content.Children.Add(new TextBlock { Text = L(key), FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("ToolSubtleBrush") });
        content.Children.Add(new TextBlock
        {
            Text = value, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true, Foreground = Brush("ToolInkBrush"),
        });
        tiles.Children.Add(new Border
        {
            Background = Brush("ToolPaperBrush"), BorderBrush = Brush("ToolLineBrush"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 10, 14, 12), MinWidth = 136, Child = content,
        });
    }

    private void AddMetric(string label, JsonElement data, string property, string unit, string numberFormat = "N1")
    {
        var number = Numeric(data, property);
        AddField(label, number is double value ? value.ToString(numberFormat, Localization.Culture) + (unit.Length == 0 ? "" : " " + unit) : L("tools.undefined"));
    }

    // A small coloured label: warm for errors, sky for warnings, plain for the rest.
    private Border Pill(string text, string background, string foreground) => new()
    {
        Background = Brush(background), CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 3),
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        Child = new TextBlock { Text = text, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Brush(foreground) },
    };

    private void RenderIssues(JsonElement data)
    {
        if (!data.TryGetProperty("issues", out var issues) || issues.ValueKind != JsonValueKind.Array || issues.GetArrayLength() == 0) return;
        var list = new StackPanel { Spacing = 8 };
        foreach (var issue in issues.EnumerateArray())
        {
            var severity = String(issue, "severity");
            var label = L(severity == "error" ? "tools.error" : severity == "warning" ? "tools.warning" : "tools.information");
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var line = String(issue, "line");
            var badge = new StackPanel { Spacing = 4 };
            badge.Children.Add(Pill(label, severity == "error" ? "ToolWarmBrush" : severity == "warning" ? "ToolSkyBrush" : "ToolHoverBrush",
                severity is "error" or "warning" ? "ToolDarkBrush" : "ToolInkBrush"));
            if (line is not null) badge.Children.Add(new TextBlock { Text = F("tools.lineNumber", ("line", line)), FontSize = 12, Foreground = Brush("ToolSubtleBrush") });
            var message = new TextBlock { Text = IssueText(issue), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = Brush("ToolInkBrush") };
            Grid.SetColumn(message, 1);
            row.Children.Add(badge);
            row.Children.Add(message);
            list.Children.Add(row);
        }
        ResultDetails.Children.Add(list);
    }

    private void RenderMetadata(JsonElement data)
    {
        var properties = data.TryGetProperty("properties", out var value) && value.ValueKind == JsonValueKind.Object ? value : data;
        foreach (var (property, label, unit) in new[] {
            ("durationSeconds", "tools.duration", "s"), ("sampleRate", "tools.sampleRate", "Hz"),
            ("bitDepth", "tools.bitDepth", "bit"), ("channels", "tools.channels", "") })
            if (properties.TryGetProperty(property, out _)) AddMetric(label, properties, property, unit, property == "durationSeconds" ? "N2" : "N0");
        var bitrate = Numeric(properties, "audioBitrateKbps") ?? Numeric(properties, "overallBitrateKbps");
        if (bitrate is double rate) AddField("tools.bitrateLabel", rate.ToString("N0", Localization.Culture) + " kb/s");
        AddField("tools.codec", String(data, "codec") ?? String(data, "format") ?? String(properties, "codec") ?? String(properties, "format"));
        if (data.TryGetProperty("tags", out var tags))
        {
            ResultDetails.Children.Add(Heading(L("tools.tags")));
            var table = new StackPanel { Spacing = 0 };
            if (tags.ValueKind == JsonValueKind.Object)
                foreach (var tag in tags.EnumerateObject()) AddTag(table, tag.Name, ValueText(tag.Value));
            else if (tags.ValueKind == JsonValueKind.Array)
                foreach (var tag in tags.EnumerateArray())
                {
                    var tagText = tag.TryGetProperty("value", out var tagValue)
                        ? tagValue.ValueKind == JsonValueKind.Object && Numeric(tagValue, "sizeBytes") is double size
                            ? F("tools.binaryTag", ("bytes", size.ToString("N0", Localization.Culture))) : ValueText(tagValue) : "";
                    AddTag(table, String(tag, "key") ?? String(tag, "name") ?? "", tagText);
                }
            ResultDetails.Children.Add(table);
        }
        if (data.TryGetProperty("artwork", out var artwork) && artwork.ValueKind == JsonValueKind.Array)
        {
            AddField("tools.artwork", F("tools.artworkCount", ("count", artwork.GetArrayLength().ToString("N0", Localization.Culture))));
            foreach (var image in artwork.EnumerateArray())
                ResultDetails.Children.Add(Note(string.Join(" · ", new[] { ArtworkFormatLabel(String(image, "mimeType")), String(image, "description"),
                    Numeric(image, "sizeBytes") is double bytes ? FormatBytes(bytes) : null }.Where(item => !string.IsNullOrEmpty(item)))));
        }
    }

    // Tag name and value on one ruled line, the names in a column of their own.
    private void AddTag(StackPanel table, string key, string value)
    {
        var localizedKey = key.ToLowerInvariant() switch
        {
            "title" or "tracktitle" => "tools.tagTitle", "artist" or "trackartist" => "tools.tagArtist",
            "album" or "albumtitle" => "tools.tagAlbum", "albumartist" => "tools.tagAlbumArtist",
            "track" or "tracknumber" => "tools.tagTrack", "disc" or "discnumber" => "tools.tagDisc",
            "year" or "date" or "recordingdate" => "tools.tagDate", "genre" => "tools.tagGenre", _ => null,
        };
        var row = new Grid { ColumnSpacing = 16, Padding = new Thickness(0, 8, 0, 8), BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Brush("ToolLineBrush") };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var name = new TextBlock { Text = localizedKey is null ? key : L(localizedKey), FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = Brush("ToolSubtleBrush") };
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = Brush("ToolInkBrush") };
        Grid.SetColumn(text, 1);
        row.Children.Add(name);
        row.Children.Add(text);
        table.Children.Add(row);
    }

    private static string ValueText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(ValueText)),
        JsonValueKind.Null or JsonValueKind.Undefined => "—",
        _ => value.ToString(),
    };

    // Each file as it was and as it will be (or now is), with its full paths on hover.
    private void RenderEntries(JsonElement data, string property)
    {
        if (!data.TryGetProperty(property, out var entries) || entries.ValueKind != JsonValueKind.Array) return;
        var list = new StackPanel { Spacing = 0 };
        foreach (var entry in entries.EnumerateArray())
        {
            var source = String(entry, "source") ?? String(entry, "input") ?? "";
            var destination = String(entry, "target") ?? String(entry, "output") ?? String(entry, "outputPath") ?? "";
            var error = String(entry, "error");
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 10, 0, 10), BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Brush("ToolLineBrush") };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var before = new TextBlock { Text = System.IO.Path.GetFileName(source), TextWrapping = TextWrapping.Wrap, Foreground = Brush("ToolSubtleBrush"), IsTextSelectionEnabled = true };
            ToolTipService.SetToolTip(before, source);
            var failed = !string.IsNullOrEmpty(error);
            var arrow = new FontIcon { Glyph = failed ? "" : "", FontSize = 12, Foreground = Brush(failed ? "ToolWarmBrush" : "ToolInkBrush"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 0, 0) };
            var after = new TextBlock
            {
                Text = destination.Length == 0 ? "—" : System.IO.Path.GetFileName(destination) + (string.IsNullOrWhiteSpace(String(entry, "sidecarTarget")) ? "" : " + .lrc"), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Brush("ToolInkBrush"),
            };
            if (destination.Length > 0) ToolTipService.SetToolTip(after, destination);
            Grid.SetColumn(arrow, 1);
            Grid.SetColumn(after, 2);
            row.Children.Add(before);
            row.Children.Add(arrow);
            row.Children.Add(after);
            list.Children.Add(row);
            if (failed)
                list.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Error, Message = EntryErrorText(error!), Margin = new Thickness(0, 6, 0, 6) });
        }
        ResultDetails.Children.Add(list);
    }

    private static string? ArtworkFormatLabel(string? mimeType) => mimeType?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "image/jpeg" or "image/jpg" => "JPEG",
        "image/png" => "PNG",
        "image/webp" => "WebP",
        "image/gif" => "GIF",
        "image/bmp" => "BMP",
        _ when mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) => mimeType[6..].ToUpperInvariant(),
        _ => mimeType,
    };

    private static string FormatBytes(double bytes) => bytes switch
    {
        >= 1048576 => (bytes / 1048576).ToString("0.#", Localization.Culture) + " MB",
        >= 1024 => (bytes / 1024).ToString("0.#", Localization.Culture) + " KB",
        _ => bytes.ToString("0", Localization.Culture) + " B",
    };

    private static string EntryErrorText(string raw)
    {
        if (EngineeringDetails.Visible) return raw;
        var lower = raw.ToLowerInvariant();
        if (lower.Contains("already exists") || lower.Contains("destination exists")) return L("tools.destinationExists");
        if (lower.Contains("access is denied") || lower.Contains("permission denied")) return L("tools.accessDenied");
        if (lower.Contains("not found") || lower.Contains("could not open") || lower.Contains("cannot find")) return L("tools.fileError");
        if (lower.Contains("encoder")) return L("tools.encoderMissing");
        return L("tools.unexpectedError");
    }

    private Grid FileRow(string path)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var names = new StackPanel();
        names.Children.Add(new TextBlock { Text = System.IO.Path.GetFileName(path), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = Brush("ToolInkBrush") });
        names.Children.Add(new TextBlock { Text = System.IO.Path.GetDirectoryName(path) ?? "", FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = Brush("ToolSubtleBrush") });
        Grid.SetColumn(names, 1);
        row.Children.Add(new FontIcon { Glyph = "", FontSize = 16, Foreground = Brush("ToolWarmBrush"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
        row.Children.Add(names);
        return row;
    }

    // The album as one bar cut where each track starts, then the tracks one per line.
    private void RenderTracks(JsonElement tracks)
    {
        var spans = tracks.EnumerateArray().Select(track => (Start: Numeric(track, "startSec"), End: Numeric(track, "endSec"))).ToArray();
        var sources = tracks.EnumerateArray().Select(track => String(track, "source") ?? String(track, "sourcePath")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string[] fills = ["ToolLimeBrush", "ToolSkyBrush", "ToolWarmBrush"];
        // One audio file: its name once, then the album as a bar cut where each track starts. Several files
        // each start again at zero, so they get no shared bar and each track names its own file.
        var oneSource = sources.Length == 1 && sources[0] is not null;
        if (oneSource) ResultDetails.Children.Add(SourceName(sources[0]!, 13));
        if (oneSource && spans.Length > 0 && spans.All(span => span.Start is not null))
        {
            var lengths = spans.Select((span, i) => (span.End ?? (i + 1 < spans.Length ? spans[i + 1].Start : null)) - span.Start).ToArray();
            // The last track usually runs to the end of a file whose length the sheet does not give:
            // it is drawn as long as an average track, fainter.
            var typical = lengths.Where(length => length > 0).Select(length => length!.Value).DefaultIfEmpty(1).Average();
            var bar = new Grid { Height = 16, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = Brush("ToolInkBrush") };
            for (var i = 0; i < spans.Length; i++)
            {
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, lengths[i] ?? typical), GridUnitType.Star) });
                var segment = new Border
                {
                    Background = Brush(fills[i % fills.Length]), Opacity = lengths[i] is null ? 0.5 : 1,
                    BorderThickness = new Thickness(i == 0 ? 0 : 1, 0, 0, 0), BorderBrush = Brush("ToolInkBrush"),
                };
                Grid.SetColumn(segment, i);
                bar.Children.Add(segment);
            }
            ResultDetails.Children.Add(bar);
        }
        var list = new StackPanel { Spacing = 0 };
        var index = 0;
        foreach (var track in tracks.EnumerateArray())
        {
            var number = String(track, "number") ?? String(track, "trackNumber") ?? (index + 1).ToString(Localization.Culture);
            var start = Numeric(track, "startSec");
            var end = Numeric(track, "endSec");
            var range = start is double from ? Time(from) + " – " + (end is double to ? Time(to) : L("tools.endOfFile")) : "";
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 8, 0, 8), BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Brush("ToolLineBrush") };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var badge = Pill(number, fills[index % fills.Length], "ToolDarkBrush");
            var names = new StackPanel();
            names.Children.Add(new TextBlock { Text = String(track, "title") ?? "", TextWrapping = TextWrapping.Wrap, Foreground = Brush("ToolInkBrush"), IsTextSelectionEnabled = true });
            if (!oneSource && (String(track, "source") ?? String(track, "sourcePath")) is { } source) names.Children.Add(SourceName(source, 12));
            var times = new TextBlock { Text = range, FontSize = 13, Foreground = Brush("ToolSubtleBrush"), VerticalAlignment = VerticalAlignment.Top };
            Grid.SetColumn(names, 1);
            Grid.SetColumn(times, 2);
            row.Children.Add(badge);
            row.Children.Add(names);
            row.Children.Add(times);
            list.Children.Add(row);
            index++;
        }
        ResultDetails.Children.Add(list);
    }

    // A file's name with its folder on hover; the worker's long-path prefix is not shown.
    private TextBlock SourceName(string path, double size)
    {
        var plain = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        var name = new TextBlock { Text = System.IO.Path.GetFileName(plain), FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = Brush("ToolSubtleBrush") };
        ToolTipService.SetToolTip(name, plain);
        return name;
    }

    private static string Time(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "—";
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss\.fff") : span.ToString(@"m\:ss\.fff");
    }

    private void RenderLoudness(JsonElement data)
    {
        AddMetric("tools.integratedLoudness", data, "integratedLufs", "LUFS");
        AddMetric("tools.loudnessRange", data, "loudnessRangeLu", "LU");
        AddMetric("tools.truePeak", data, "truePeakDbtp", "dBTP");
        AddMetric("tools.samplePeak", data, "samplePeakDbfs", "dBFS");
        AddField("tools.method", String(data, "standard") ?? String(data, "method"));
        ResultDetails.Children.Add(Note(L("tools.undefinedNotice")));
        if (data.TryGetProperty("channelMeasurements", out var channels) && channels.ValueKind == JsonValueKind.Array)
        {
            var channelIndex = 0;
            foreach (var channel in channels.EnumerateArray())
            {
                ResultDetails.Children.Add(Heading(F("tools.channel", ("number", (++channelIndex).ToString("N0", Localization.Culture)))));
                AddMetric("tools.truePeak", channel, "truePeakDbtp", "dBTP");
                AddMetric("tools.samplePeak", channel, "samplePeakDbfs", "dBFS");
            }
        }
    }

    private static string Confidence(string? value) => L(value switch { "high" => "tools.confidenceHigh", "medium" => "tools.confidenceMedium", _ => "tools.confidenceLow" });

    // The worker writes findings in English only. Known issue types and clue kinds are said in the page's
    // language, the fixed limits in its own words (the notice above already says clues are not proof),
    // and anything new keeps the worker's sentence.
    private static string? Known(string key) => L(key) is var text && text != key ? text : null;

    private static string IssueText(JsonElement issue) =>
        (String(issue, "type") is { } type ? Known($"tools.issue.{type}") : null) ?? String(issue, "message") ?? "";

    private static string? ClueText(JsonElement clue, JsonElement data)
    {
        var message = clue.ValueKind == JsonValueKind.String ? clue.GetString() : String(clue, "message");
        var kind = clue.ValueKind == JsonValueKind.Object ? String(clue, "kind") : null;
        if (kind == "currentCodec") return String(data, "codec") is { Length: > 0 } codec ? F("tools.clue.currentCodec", ("codec", codec)) : message;
        return (kind is null ? null : Known($"tools.clue.{kind}")) ?? message;
    }

    private void RenderMessages(JsonElement data, string property)
    {
        if (!data.TryGetProperty(property, out var messages) || messages.ValueKind != JsonValueKind.Array) return;
        var texts = property == "limits"
            ? new[] { "tools.limit.history", "tools.limit.bandwidth", "tools.limit.average" }.Select(key => L(key)).ToList()
            : messages.EnumerateArray().Select(clue => ClueText(clue, data)).OfType<string>().ToList();
        ResultDetails.Children.Add(Heading(L(property == "clues" ? "tools.clues" : "tools.limits")));
        foreach (var message in texts)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var dot = new Ellipse { Width = 6, Height = 6, Fill = Brush(property == "clues" ? "ToolWarmBrush" : "ToolSubtleBrush"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 0, 0) };
            var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = Brush("ToolInkBrush") };
            Grid.SetColumn(text, 1);
            row.Children.Add(dot);
            row.Children.Add(text);
            ResultDetails.Children.Add(row);
        }
    }

    // Channel colours of the doodles' screen, which stays dark in both themes: sky and warm first, as in the demo.
    private static readonly string[] ChannelBrushes = ["ToolSkyBrush", "ToolWarmBrush", "ToolLimeBrush", "ToolOkBrush"];

    private void RenderSpectrum(JsonElement data)
    {
        AddMetric("tools.sampleRate", data, "sampleRate", "Hz", "N0");
        AddMetric("tools.channels", data, "channels", "", "N0");
        AddMetric("tools.duration", data, "durationSeconds", "s", "N2");
        if (!data.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array || points.GetArrayLength() < 2) return;
        ResultDetails.Children.Add(Heading(L("tools.spectrum")));
        ResultDetails.Children.Add(Note(L("tools.spectrumNotice")));
        var nyquist = (Numeric(data, "sampleRate") ?? 48000) / 2;
        minimumFrequency = Math.Clamp(minimumFrequency, 0, Math.Max(0, nyquist - 1));
        maximumFrequency = Math.Clamp(maximumFrequency, minimumFrequency + 1, Math.Max(minimumFrequency + 1, nyquist));
        var minimum = Number("tools.frequencyFrom", minimumFrequency, 0, nyquist - 1, 100);
        var maximum = Number("tools.frequencyTo", maximumFrequency, 1, nyquist, 100);
        minimum.ValueChanged += (_, _) => { minimumFrequency = minimum.Value; DrawSpectrum(); };
        maximum.ValueChanged += (_, _) => { maximumFrequency = maximum.Value; DrawSpectrum(); };
        var range = new Grid { ColumnSpacing = 12, MaxWidth = 480, HorizontalAlignment = HorizontalAlignment.Left };
        range.ColumnDefinitions.Add(new ColumnDefinition());
        range.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(maximum, 1);
        range.Children.Add(minimum);
        range.Children.Add(maximum);
        ResultDetails.Children.Add(range);
        spectrumCanvas = new Microsoft.UI.Xaml.Controls.Canvas { Height = 240, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 1 };
        spectrumCanvas.SizeChanged += (_, _) => DrawSpectrum();
        spectrumCanvas.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, L("tools.spectrum"));
        ResultDetails.Children.Add(new Border
        {
            Background = Brush("ToolScreenBrush"),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(12), Child = spectrumCanvas,
        });
        spectrumScale = Note(""); ResultDetails.Children.Add(spectrumScale);
        DrawSpectrum();
    }

    private void DrawSpectrum()
    {
        if (spectrumCanvas is null || result is null || !result.Data.TryGetProperty("points", out var points)) return;
        spectrumCanvas.Children.Clear();
        if (!double.IsFinite(minimumFrequency) || !double.IsFinite(maximumFrequency) || minimumFrequency >= maximumFrequency)
        { if (spectrumScale is not null) spectrumScale.Text = L("tools.invalidRange"); return; }
        var width = spectrumCanvas.ActualWidth;
        if (width < 1) return;
        spectrumCanvas.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, 240) };
        var grid = new SolidColorBrush(Windows.UI.Color.FromArgb(48, 0xEE, 0xF1, 0xEF));
        for (var row = 0; row <= 4; row++)
            spectrumCanvas.Children.Add(new Line { X1 = 0, X2 = width, Y1 = row * 60, Y2 = row * 60, Stroke = grid, StrokeThickness = 1, StrokeDashArray = [2, 3] });
        var channels = Math.Clamp((int)(Numeric(result.Data, "channels") ?? 1), 1, 8);
        for (var channel = 0; channel < channels; channel++)
        {
            var line = new Polyline { Stroke = Brush(ChannelBrushes[channel % ChannelBrushes.Length]), StrokeThickness = 1.5, Points = new PointCollection(), Opacity = channel < 4 ? 1 : 0.6 };
            foreach (var point in points.EnumerateArray())
            {
                var frequency = Numeric(point, "frequencyHz");
                double? db = null;
                if (point.TryGetProperty("channelDb", out var band) && band.ValueKind == JsonValueKind.Array && band.GetArrayLength() > channel)
                {
                    var item = band[channel];
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var value) && double.IsFinite(value)) db = value;
                }
                else db = Numeric(point, "db");
                if (frequency is not double hz || hz < minimumFrequency || hz > maximumFrequency || db is not double level) continue;
                line.Points.Add(new Point((hz - minimumFrequency) / (maximumFrequency - minimumFrequency) * width,
                    (0 - Math.Clamp(level, -120, 0)) / 120 * 240));
            }
            spectrumCanvas.Children.Add(line);
        }
        if (spectrumScale is not null) spectrumScale.Text = F("tools.spectrumScale", ("from", minimumFrequency.ToString("N0", Localization.Culture)),
            ("to", maximumFrequency.ToString("N0", Localization.Culture)), ("channels", channels.ToString("N0", Localization.Culture)));
    }
}
