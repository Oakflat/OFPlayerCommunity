using System.Globalization;

namespace OFPlayer.WinUI.Core.Stats;

public static class ListeningDurationFormatter
{
    public static string Format(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return "0m";

        var roundedSeconds = Math.Round(seconds);
        if (roundedSeconds < 60) return $"{Math.Max(1, (int)roundedSeconds)}s";

        var totalMinutes = (int)Math.Round(seconds / 60.0);
        if (totalMinutes < 60) return $"{totalMinutes}m";

        return string.Create(CultureInfo.InvariantCulture, $"{totalMinutes / 60}h {totalMinutes % 60:D2}m");
    }
}
