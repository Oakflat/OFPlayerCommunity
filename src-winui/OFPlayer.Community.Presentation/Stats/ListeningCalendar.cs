using System.Globalization;

namespace OFPlayer.WinUI.Core.Stats;

public static class ListeningCalendar
{
    public static bool TryParseDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    // The host subtracts this offset from UTC to get local time.
    public static int TimezoneOffsetMinutes(DateTimeOffset localTime) => -(int)localTime.Offset.TotalMinutes;

    public static double ColumnWidth(double viewportWidth, int columns, bool weekly, double rasterScale)
    {
        // Reserve 8 DIPs inside the actual viewport and round each column down to a device pixel.
        var width = Math.Floor(Math.Max(0, viewportWidth - 8) / columns);
        if (weekly) width = Math.Min(22, width); // 20 DIP square plus its two margins
        return Math.Floor(width * rasterScale) / rasterScale;
    }
}
