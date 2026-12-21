using OFPlayer.WinUI.Core.Lyrics;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private LyricsOffsetStore? lyricsOffsetStore;
    private IReadOnlyList<LyricTimeline.DisplayLine> baseLyricTimeline = Array.Empty<LyricTimeline.DisplayLine>();
    private int appliedLyricsOffsetMs;
    private int draftLyricsOffsetMs;
    private bool lyricsOffsetBusy;

    private LyricsOffsetStore OffsetStore => lyricsOffsetStore ??=
        new(Path.Combine(hostService?.DataRoot ?? ApplicationDataPaths.Root, "lyrics-offsets.json"));

    public int LyricsOffsetMs => draftLyricsOffsetMs;
    public bool IsLyricsOffsetDirty => appliedLyricsOffsetMs != draftLyricsOffsetMs;
    public bool IsLyricsOffsetBusy => lyricsOffsetBusy;
    public bool CanWriteLyricsOffsetToFile => CanAdjustLyricsOffset && !lyricsOffsetBusy && LyricsOffsetMs != 0 &&
        string.Equals(Path.GetExtension(LyricsSourceText), ".lrc", StringComparison.OrdinalIgnoreCase) &&
        File.Exists(LyricsSourceText);

    private bool CanAdjustLyricsOffset => CanEditPlaybackLyrics && HasLyricsLines &&
        lyricsTrackId is not null && lyricsTrackId == playback.ActiveTrackId;

    public void AdjustLyricsOffset(int deltaMs) => SetDraftLyricsOffset(LyricsOffsetStore.Clamp((long)LyricsOffsetMs + deltaMs));

    public void ResetLyricsOffset() => SetDraftLyricsOffset(0);

    private void SetDraftLyricsOffset(int offset)
    {
        if (!CanAdjustLyricsOffset || lyricsOffsetBusy || draftLyricsOffsetMs == offset) return;
        draftLyricsOffsetMs = offset;
        RebuildOffsetLyrics(playback.PositionSeconds);
    }

    public Task ApplyLyricsOffsetAsync() => IsLyricsOffsetDirty ? SaveLyricsOffsetAsync(null) : Task.CompletedTask;

    public Task WriteLyricsOffsetToFileAsync() => CanWriteLyricsOffsetToFile
        ? SaveLyricsOffsetAsync(LyricsSourceText) : Task.CompletedTask;

    private async Task SaveLyricsOffsetAsync(string? file)
    {
        if (!CanAdjustLyricsOffset || lyricsOffsetBusy || lyricsTrackId is not { } trackId) return;
        var store = OffsetStore;
        var offset = draftLyricsOffsetMs;
        lyricsOffsetBusy = true;
        NotifyLyricsOffset();
        try
        {
            if (file is null)
            {
                await Task.Run(() => store.SetOffset(trackId, offset));
                if (lyricsTrackId == trackId) appliedLyricsOffsetMs = offset;
                return;
            }

            var previous = await Task.Run(() =>
            {
                var saved = store.GetOffset(trackId);
                store.SetOffset(trackId, 0);
                return saved;
            });
            try
            {
                await LrcOffsetWriter.WriteAsync(file, offset);
            }
            catch
            {
                await Task.Run(() => store.SetOffset(trackId, previous));
                throw;
            }

            if (lyricsTrackId == trackId && LyricsSourceText == file)
            {
                appliedLyricsOffsetMs = draftLyricsOffsetMs = 0;
                await ReloadLyricsAsync(playback.PositionSeconds);
            }
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
        finally
        {
            lyricsOffsetBusy = false;
            NotifyLyricsOffset();
        }
    }

    private void SetBaseLyrics(string? trackId, string source, IReadOnlyList<LyricTimeline.DisplayLine> timeline,
        double positionSeconds)
    {
        if (trackId != lyricsTrackId || source != LyricsSourceText)
        {
            appliedLyricsOffsetMs = draftLyricsOffsetMs = trackId is null ? 0 : ReadSavedLyricsOffset(trackId);
        }
        lyricsTrackId = trackId;
        LyricsSourceText = source;
        baseLyricTimeline = timeline;
        RebuildOffsetLyrics(positionSeconds);
    }

    private int ResolveLyricsOffset(string trackId) =>
        lyricsTrackId == trackId ? draftLyricsOffsetMs : ReadSavedLyricsOffset(trackId);

    private int ReadSavedLyricsOffset(string trackId)
    {
        try { return OffsetStore.GetOffset(trackId); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            PreviewLog.Write($"lyrics offset load failed: {error.GetType().Name}");
            return 0;
        }
    }

    private static LyricTimeline.DisplayLine ShiftLyricLine(LyricTimeline.DisplayLine line, int offsetMs)
    {
        if (offsetMs == 0) return line;
        var delta = offsetMs / 1000.0;
        double? Shift(double? value) => value is { } seconds ? Math.Max(0, seconds + delta) : null;
        return line with
        {
            StartSeconds = Shift(line.StartSeconds),
            EndSeconds = Shift(line.EndSeconds),
            Words = line.Words.Select(word => word with
            {
                StartSeconds = Shift(word.StartSeconds),
                EndSeconds = Shift(word.EndSeconds),
            }).ToArray(),
        };
    }

    private void RebuildOffsetLyrics(double positionSeconds)
    {
        activeLyricIndices.Clear();
        lyricTimeline.Clear();
        LyricsLines.Clear();
        foreach (var original in baseLyricTimeline)
        {
            var line = ShiftLyricLine(original, draftLyricsOffsetMs);
            lyricTimeline.Add(line);
            LyricsLines.Add(new LyricLineRow(line.Index, line.Text, line.Translation, false)
            {
                Roman = line.Roman,
                Words = line.Words,
                IsBackground = line.IsBackground,
                IsDuet = line.IsDuet,
                Agent = line.Agent,
                StartSeconds = line.StartSeconds,
                EndSeconds = line.EndSeconds,
            });
        }
        lyricsVersion++;
        RaisePropertyChanged(nameof(LyricsVersion));
        RaisePropertyChanged(nameof(HasLyricsLines));
        NotifyLyricsOffset();
        UpdateActiveLyricLine(positionSeconds);
        LyricsChanged?.Invoke();
    }

    private void NotifyLyricsOffset()
    {
        RaisePropertyChanged(nameof(LyricsOffsetMs));
        RaisePropertyChanged(nameof(IsLyricsOffsetDirty));
        RaisePropertyChanged(nameof(IsLyricsOffsetBusy));
        RaisePropertyChanged(nameof(CanWriteLyricsOffsetToFile));
    }
}
