namespace OFPlayer.WinUI.Core.Playback;

/// <summary>
/// The tracks a user skip would walk after the current one, in order. Mirrors
/// <see cref="PlaybackOrder.Resolve"/>: any repeat mode other than "none" wraps
/// around, and a current track outside the queue starts from the queue head.
/// </summary>
public sealed record UpcomingTracks(IReadOnlyList<string> TrackIds, int Total)
{
    public static readonly UpcomingTracks Empty = new(Array.Empty<string>(), 0);

    public static UpcomingTracks Resolve(
        IEnumerable<string?>? order, string? currentTrackId, string repeatMode, int limit)
    {
        var queue = PlaybackOrder.Normalize(order);
        var active = currentTrackId?.Trim() ?? string.Empty;
        var index = active.Length > 0 ? queue.IndexOf(active) : -1;
        if (index < 0) return new(queue.Take(Math.Max(0, limit)).ToList(), queue.Count);

        var after = queue.Skip(index + 1);
        var wraps = repeatMode != PlaybackOrder.RepeatNone;
        var walk = wraps ? after.Concat(queue.Take(index)) : after;
        var total = wraps ? queue.Count - 1 : queue.Count - index - 1;
        return new(walk.Take(Math.Max(0, limit)).ToList(), total);
    }
}
