using System.Text.Json;

namespace OFPlayer.WinUI.Core.Catalog;

/// <summary>A versioned, profile-local album card preference, never a playback setting.</summary>
public sealed class AlbumSortDefault
{
    private const string Key = "albumCardSortDefault";
    private AlbumSortDefault(string option, bool configured, bool writable)
    { Option = option; IsConfigured = configured; IsWritable = writable; }

    public string Option { get; }
    public bool IsConfigured { get; }
    public bool IsWritable { get; }

    public static AlbumSortDefault Create(string option) => ValidOption(option)
        ? new(option, true, true) : throw new ArgumentException("Unknown album card sort option.", nameof(option));

    public object ToWireValue()
    {
        if (!IsWritable) throw new InvalidOperationException("Unknown preference data must not be overwritten.");
        return new { version = 1, option = Option };
    }

    public static AlbumSortDefault FromLoadResponse(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object ||
            response.EnumerateObject().Count(p => p.Name == "preferences") != 1)
            throw new FormatException("Missing preferences load envelope.");
        var preferences = response.GetProperty("preferences");
        // The native host represents a new profile with a null preferences row.
        if (preferences.ValueKind == JsonValueKind.Null) return new("name", false, true);
        if (preferences.ValueKind != JsonValueKind.Object)
            throw new FormatException("Invalid preferences load envelope.");
        var count = preferences.EnumerateObject().Count(p => p.Name == Key);
        if (count == 0) return new("name", false, true);
        return count == 1 && TryRead(preferences.GetProperty(Key), out var option)
            ? new(option!, true, true) : new("name", false, false);
    }

    public static AlbumSortDefault ConfirmSaveResponse(JsonElement response, AlbumSortDefault requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        // Save returns RAW merged preferences, unlike the wrapped load result.
        if (!requested.IsWritable || response.ValueKind != JsonValueKind.Object ||
            response.EnumerateObject().Count(p => p.Name == Key) != 1 ||
            !TryRead(response.GetProperty(Key), out var option) || option != requested.Option)
            throw new FormatException("The host did not confirm the requested album sort default.");
        return new(option!, true, true);
    }

    private static bool TryRead(JsonElement value, out string? option)
    {
        option = null;
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = value.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Length != 2 || names.Count(n => n == "version") != 1 || names.Count(n => n == "option") != 1)
            return false;
        var version = value.GetProperty("version");
        var choice = value.GetProperty("option");
        if (version.ValueKind != JsonValueKind.Number || version.GetRawText() != "1" ||
            choice.ValueKind != JsonValueKind.String || !ValidOption(choice.GetString())) return false;
        option = choice.GetString();
        return true;
    }

    private static bool ValidOption(string? option) => option is "name" or "track-count" or "duration";
}
