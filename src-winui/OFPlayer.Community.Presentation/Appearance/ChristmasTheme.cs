using System.Text.Json;

namespace OFPlayer.WinUI.Core.Appearance;

/// <summary>The saved preference for using the Christmas scene.</summary>
public static class ChristmasTheme
{
    public const string PreferenceKey = "christmasTheme";
    public const string Auto = "auto";
    public const string On = "on";
    public const string Off = "off";

    public static string Normalize(string? value) => value is Auto or On or Off ? value : Auto;

    public static string FromPreferences(JsonElement preferences) =>
        preferences.ValueKind == JsonValueKind.Object && preferences.TryGetProperty(PreferenceKey, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? Normalize(value.GetString())
            : Auto;

    public static bool IsChristmasWindow(DateTime local) => SceneArt.SeasonFor(local) == SceneSeason.Christmas;

    public static bool IsActive(string? preference, DateTime local) => Normalize(preference) switch
    {
        On => true,
        Off => false,
        _ => IsChristmasWindow(local),
    };

    public static string ChoosePreference(bool enabled, DateTime local)
    {
        if (IsChristmasWindow(local)) return enabled ? Auto : Off;
        return enabled ? On : Auto;
    }
}
