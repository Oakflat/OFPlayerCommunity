namespace OFPlayer.WinUI.Core.Playback;

public static class ShuffleQueueOrder
{
    public static IReadOnlyList<string> RestoreOrder(IReadOnlyList<string> unshuffledBase,
        IReadOnlyList<string> currentQueue)
    {
        var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in currentQueue) remaining[id] = remaining.GetValueOrDefault(id) + 1;

        var surviving = new List<string>();
        var slots = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in unshuffledBase)
        {
            if (remaining.GetValueOrDefault(id) == 0) continue;
            remaining[id]--;
            slots[id] = slots.GetValueOrDefault(id) + 1;
            surviving.Add(id);
        }

        var restored = currentQueue.ToArray();
        var next = 0;
        for (var i = 0; i < restored.Length; i++)
        {
            var id = currentQueue[i];
            if (slots.GetValueOrDefault(id) == 0) continue;
            slots[id]--;
            restored[i] = surviving[next++];
        }
        return restored;
    }
}
