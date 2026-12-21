namespace OFPlayer.WinUI.Core.Catalog;

public static class TrackSelectionRange
{
    public static IReadOnlyList<string> ComputeRange(IReadOnlyList<string> orderedIds, string? anchorId, string clickedId)
    {
        var anchorIndex = -1;
        var clickedIndex = -1;
        for (var index = 0; index < orderedIds.Count; index++)
        {
            var id = orderedIds[index];
            if (anchorIndex < 0 && id == anchorId) anchorIndex = index;
            if (clickedIndex < 0 && id == clickedId) clickedIndex = index;
            if (anchorIndex >= 0 && clickedIndex >= 0) break;
        }

        if (clickedIndex < 0) return Array.Empty<string>();
        if (anchorIndex < 0) return new[] { clickedId };

        var start = Math.Min(anchorIndex, clickedIndex);
        var length = Math.Abs(anchorIndex - clickedIndex) + 1;
        var result = new string[length];
        for (var index = 0; index < length; index++) result[index] = orderedIds[start + index];
        return result;
    }
}
