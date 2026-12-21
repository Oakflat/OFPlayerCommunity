namespace OFPlayer.WinUI.Core.Navigation;

public sealed class ScrollPositionMemory
{
    public const int Capacity = 64;
    public readonly record struct Position(double VerticalOffset, int WindowOffset = 0,
        int FirstVisibleTrack = -1, double TrackTop = 0);

    private readonly LinkedList<(string Scope, Position Position)> recent = new();
    private readonly Dictionary<string, LinkedListNode<(string Scope, Position Position)>> entries = new(StringComparer.Ordinal);

    public void Save(string scope, Position position)
    {
        if (!double.IsFinite(position.VerticalOffset) || position.VerticalOffset < 0) return;
        if (entries.Remove(scope, out var existing)) recent.Remove(existing);
        entries.Add(scope, recent.AddLast((scope, position)));
        if (entries.Count <= Capacity) return;
        entries.Remove(recent.First!.Value.Scope);
        recent.RemoveFirst();
    }

    public bool TryGet(string scope, out Position position)
    {
        position = default;
        if (!entries.TryGetValue(scope, out var node)) return false;
        recent.Remove(node);
        recent.AddLast(node);
        position = node.Value.Position;
        return true;
    }
}
