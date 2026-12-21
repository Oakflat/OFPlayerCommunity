using System.Text.Json;

namespace OFPlayer.WinUI.Core.Playback;

public static class CapsulePositionStore
{
    private const string FileName = "capsule-position.json";

    public static bool TryLoad(string rootDirectory, out double x, out double y)
    {
        x = y = 0;
        try
        {
            var path = Path.Combine(Path.GetFullPath(rootDirectory), FileName);
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var document = JsonDocument.Parse(file);
            var position = document.RootElement;
            if (position.ValueKind != JsonValueKind.Object ||
                !TryReadCoordinate(position, "x", out var savedX) ||
                !TryReadCoordinate(position, "y", out var savedY))
                return false;

            (x, y) = (savedX, savedY);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static void Save(string rootDirectory, double x, double y)
    {
        if (!double.IsFinite(x)) throw new ArgumentOutOfRangeException(nameof(x));
        if (!double.IsFinite(y)) throw new ArgumentOutOfRangeException(nameof(y));

        var directory = Directory.CreateDirectory(rootDirectory).FullName;
        var path = Path.Combine(directory, FileName);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, new { x, y });
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static void Clear(string rootDirectory)
    {
        try { File.Delete(Path.Combine(Path.GetFullPath(rootDirectory), FileName)); }
        catch (DirectoryNotFoundException) { }
    }

    private static bool TryReadCoordinate(JsonElement position, string key, out double value)
    {
        value = 0;
        return position.TryGetProperty(key, out var coordinate) && coordinate.ValueKind == JsonValueKind.Number &&
            coordinate.TryGetDouble(out value) && double.IsFinite(value);
    }
}
