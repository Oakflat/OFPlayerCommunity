using System.Text.Json;
using OFPlayer.WinUI.Core.Stats;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>
/// R3 UI17: full listening-stats snapshot loader for the stats dialog
/// (the settings summary line keeps using ListeningStatsText).
/// </summary>
public sealed partial class MainViewModel
{
    public async Task<ListeningStatsData?> LoadStatsSnapshotAsync(int days = 120)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Stats.LoadStatsSnapshotAsync");
        if (client is null)
        {
            return null;
        }

        try
        {
            // Pass the selected range and local offset so calendar boundaries
            // agree with the host aggregation.
            var offsetMinutes = ListeningCalendar.TimezoneOffsetMinutes(DateTimeOffset.Now);
            var result = await client.SendAsync(
                "desktop_history_load_stats",
                new { request = new { days, timezoneOffsetMinutes = offsetMinutes } },
                CancellationToken.None);
            return ListeningStatsData.Parse(result);
        }
        catch (Exception error)
        {
            ReportCommandError(error);
            return null;
        }
    }

    private static string BuildStatsSummary(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("summary", out var summary) ||
            summary.ValueKind != JsonValueKind.Object)
        {
            return Localization.Get("stats.summary.empty");
        }

        var lines = new List<string>();
        var playCount = ReadStatsInt(summary, "playCount");
        var totalMinutes = ReadStatsNumber(summary, "totalSeconds") / 60.0;
        var trackCount = ReadStatsInt(summary, "trackCount");
        var albumCount = ReadStatsInt(summary, "albumCount");
        var activeDays = ReadStatsInt(summary, "activeDays");
        var streak = ReadStatsInt(summary, "longestStreakDays");

        lines.Add(Localization.Format("stats.summary.plays",
            ("count", playCount.ToString("N0", Localization.Culture)),
            ("minutes", totalMinutes.ToString("0.#", Localization.Culture))));
        lines.Add(Localization.Format("stats.summary.collection",
            ("tracks", trackCount.ToString("N0", Localization.Culture)),
            ("albums", albumCount.ToString("N0", Localization.Culture)),
            ("days", activeDays.ToString("N0", Localization.Culture)),
            ("streak", streak.ToString("N0", Localization.Culture))));

        if (result.TryGetProperty("topTracks", out var topTracks) &&
            topTracks.ValueKind == JsonValueKind.Array &&
            topTracks.GetArrayLength() > 0)
        {
            var top = topTracks[0];
            var title = ReadStatsText(top, "title");
            var artist = ReadStatsText(top, "artist");
            var topPlays = ReadStatsInt(top, "playCount");

            if (!string.IsNullOrEmpty(title))
            {
                lines.Add(Localization.Format("stats.summary.top",
                    ("track", title + (artist.Length > 0 ? $" · {artist}" : string.Empty)),
                    ("count", topPlays.ToString("N0", Localization.Culture))));
            }
        }

        return string.Join(Environment.NewLine, lines);
    }
}
