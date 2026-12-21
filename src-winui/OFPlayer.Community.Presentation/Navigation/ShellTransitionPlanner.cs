namespace OFPlayer.WinUI.Core.Navigation;

public enum ShellTransitionKind
{
    None,
    WorldHorizontal,
    WorldVideo,
    SettingsEnter,
    SettingsLeave,
    StageElevation,
    VerticalDeck,
}

public readonly record struct ShellTransitionPlan(ShellTransitionKind Kind, int Direction);

public static class ShellTransitionPlanner
{
    public static ShellTransitionPlan Plan(string fromPage, string toPage, int fromOrder, int toOrder,
        bool navigatingBack, bool worldSwitch)
    {
        if (fromPage == toPage) return new(ShellTransitionKind.None, 0);
        if (toPage == "Settings") return new(ShellTransitionKind.SettingsEnter, 1);
        if (fromPage == "Settings") return new(ShellTransitionKind.SettingsLeave, -1);
        if (toPage == "Opened") return new(ShellTransitionKind.StageElevation, 1);

        var fromWorld = WorldOrder(fromPage);
        var toWorld = WorldOrder(toPage);
        if (worldSwitch || (fromWorld.HasValue && toWorld.HasValue))
        {
            var kind = fromPage == "Video" || toPage == "Video"
                ? ShellTransitionKind.WorldVideo : ShellTransitionKind.WorldHorizontal;
            var fromSlot = fromWorld ?? fromOrder;
            var toSlot = toWorld ?? toOrder;
            var direction = toSlot == fromSlot ? (navigatingBack ? -1 : 1) : (toSlot > fromSlot ? 1 : -1);
            return new(kind, direction);
        }

        return new(ShellTransitionKind.VerticalDeck, navigatingBack || toOrder < fromOrder ? -1 : 1);
    }

    private static int? WorldOrder(string page) => page switch
    {
        "Library" => 0,
        "Cloud" => 1,
        "Video" => 2,
        _ => null,
    };
}
