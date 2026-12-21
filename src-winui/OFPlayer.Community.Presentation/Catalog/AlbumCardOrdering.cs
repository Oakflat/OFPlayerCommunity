namespace OFPlayer.WinUI.Core.Catalog;

public enum AlbumCardSortOrder
{
    Native = 0,
    TrackCountDescending = 1,
    DurationDescending = 2,
}

/// <summary>Presentation-only ordering of complete native album groups.</summary>
public static class AlbumCardOrdering
{
    public static IReadOnlyList<AlbumYearGroup> Apply(
        IReadOnlyList<AlbumYearGroup> groups, AlbumCardSortOrder order)
    {
        ArgumentNullException.ThrowIfNull(groups);
        // OrderByDescending is stable: equal numeric values retain their
        // incoming positions, never a culture/UTF-16 comparison of opaque keys.
        // Neither the source list nor its group objects are changed.
        return order switch
        {
            AlbumCardSortOrder.Native => groups,
            AlbumCardSortOrder.TrackCountDescending => groups.OrderByDescending(group => group.TrackCount).ToArray(),
            AlbumCardSortOrder.DurationDescending => groups.OrderByDescending(group => group.DurationSeconds).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(order), order, "Unknown album card sort order."),
        };
    }
}
