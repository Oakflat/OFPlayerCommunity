namespace OFPlayer.WinUI.Core.Catalog;

public static class PlaybackSelection
{
    // A click can arrive before its playback snapshot. Only a pick unrelated to both tracks stays pinned.
    public static bool FollowsPlayback(string? selected, string? previous, string? active) =>
        selected is null || selected == previous || selected == active;

    public static T? ResolveRow<T>(T? picked, string? previous, string? active, IEnumerable<T> tracks, Func<T, string> id)
        where T : class
    {
        var pickedId = picked is null ? null : id(picked);
        if (active is null) return pickedId == previous ? null : picked;
        if (!FollowsPlayback(pickedId, previous, active)) return picked;
        var row = tracks.FirstOrDefault(item => id(item) == active);
        return row ?? (active != previous && pickedId == previous ? null : picked);
    }
}
