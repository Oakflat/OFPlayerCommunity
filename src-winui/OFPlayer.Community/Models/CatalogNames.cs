using System.Text.Json;

namespace OFPlayer_WinUI.Models;

internal static class CatalogNames
{
    internal static bool IsKnown(string? value) => !string.IsNullOrWhiteSpace(value) && value.Trim() is not
        ("—" or "未知艺术家" or "未知专辑" or "Unknown Artist" or "Unknown artist" or "Unknown Album" or "Unknown album") &&
        value != Services.Localization.Get("track.unknownArtist");

    internal static IReadOnlyList<string> Single(string? value) => IsKnown(value) ? new[] { value!.Trim() } : Array.Empty<string>();

    // Rust supplies normalized credits. Legacy/remote payloads can still omit the array.
    internal static IReadOnlyList<string> ReadArtists(JsonElement element)
    {
        var names = element.TryGetProperty("artists", out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!.Trim())
                .Where(IsKnown).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : Array.Empty<string>();
        return names.Length > 0 ? names : Single(element.TryGetProperty("artist", out var artist) && artist.ValueKind == JsonValueKind.String ? artist.GetString() : null);
    }
}
