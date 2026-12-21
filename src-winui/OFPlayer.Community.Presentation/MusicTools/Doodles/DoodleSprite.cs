namespace OFPlayer.WinUI.Core.MusicTools.Doodles;

/// <summary>
/// A pixel sprite in the website's map format (src/utils/pixelSprite.js): one character per pixel,
/// '#' ink, o warm, l lime, s sky, w light, d dark, m muted, x screen, '.' empty.
/// </summary>
public sealed class DoodleSprite
{
    private DoodleSprite(int width, int height, (DoodleColor Color, int X, int Y, int Length)[] runs) =>
        (Width, Height, Runs) = (width, height, runs);

    public int Width { get; }
    public int Height { get; }
    public IReadOnlyList<(DoodleColor Color, int X, int Y, int Length)> Runs { get; }

    public static DoodleColor? ColorOf(char key) => key switch
    {
        '#' => DoodleColor.Ink, 'o' => DoodleColor.Warm, 'l' => DoodleColor.Lime, 's' => DoodleColor.Sky,
        'w' => DoodleColor.Light, 'd' => DoodleColor.Dark, 'm' => DoodleColor.Muted, 'x' => DoodleColor.Screen,
        '.' => null, _ => throw new FormatException($"Unknown sprite key '{key}'."),
    };

    public static DoodleSprite Parse(params string[] rows)
    {
        var runs = new List<(DoodleColor, int, int, int)>();
        for (var y = 0; y < rows.Length; y++)
        {
            var row = rows[y];
            var x = 0;
            while (x < row.Length)
            {
                var key = row[x];
                var end = x + 1;
                while (end < row.Length && row[end] == key) end++;
                if (ColorOf(key) is DoodleColor color) runs.Add((color, x, y, end - x));
                x = end;
            }
        }
        return new DoodleSprite(rows.Length == 0 ? 0 : rows.Max(row => row.Length), rows.Length, runs.ToArray());
    }
}

/// <summary>The doodles' 3×5 pixel font; M, N, W and a few symbols are wider so they stay legible.</summary>
public static class DoodleFont
{
    private static readonly Dictionary<char, DoodleSprite> Glyphs = new Dictionary<char, string[]>
    {
        ['A'] = [".#.", "#.#", "###", "#.#", "#.#"], ['B'] = ["##.", "#.#", "##.", "#.#", "##."],
        ['C'] = [".##", "#..", "#..", "#..", ".##"], ['D'] = ["##.", "#.#", "#.#", "#.#", "##."],
        ['E'] = ["###", "#..", "##.", "#..", "###"], ['F'] = ["###", "#..", "##.", "#..", "#.."],
        ['G'] = [".##", "#..", "#.#", "#.#", ".##"], ['H'] = ["#.#", "#.#", "###", "#.#", "#.#"],
        ['I'] = ["###", ".#.", ".#.", ".#.", "###"], ['J'] = ["..#", "..#", "..#", "#.#", ".#."],
        ['K'] = ["#.#", "#.#", "##.", "#.#", "#.#"], ['L'] = ["#..", "#..", "#..", "#..", "###"],
        ['M'] = ["#...#", "##.##", "#.#.#", "#...#", "#...#"], ['N'] = ["#..#", "##.#", "#.##", "#..#", "#..#"],
        ['O'] = [".#.", "#.#", "#.#", "#.#", ".#."], ['P'] = ["##.", "#.#", "##.", "#..", "#.."],
        ['Q'] = [".#.", "#.#", "#.#", "##.", ".##"], ['R'] = ["##.", "#.#", "##.", "#.#", "#.#"],
        ['S'] = [".##", "#..", ".#.", "..#", "##."], ['T'] = ["###", ".#.", ".#.", ".#.", ".#."],
        ['U'] = ["#.#", "#.#", "#.#", "#.#", "###"], ['V'] = ["#.#", "#.#", "#.#", "#.#", ".#."],
        ['W'] = ["#...#", "#...#", "#.#.#", "##.##", "#...#"], ['X'] = ["#.#", "#.#", ".#.", "#.#", "#.#"],
        ['Y'] = ["#.#", "#.#", ".#.", ".#.", ".#."], ['Z'] = ["###", "..#", ".#.", "#..", "###"],
        ['0'] = ["###", "#.#", "#.#", "#.#", "###"], ['1'] = [".#.", "##.", ".#.", ".#.", "###"],
        ['2'] = ["##.", "..#", ".#.", "#..", "###"], ['3'] = ["##.", "..#", ".#.", "..#", "##."],
        ['4'] = ["#.#", "#.#", "###", "..#", "..#"], ['5'] = ["###", "#..", "##.", "..#", "##."],
        ['6'] = [".##", "#..", "###", "#.#", "###"], ['7'] = ["###", "..#", ".#.", ".#.", ".#."],
        ['8'] = ["###", "#.#", "###", "#.#", "###"], ['9'] = ["###", "#.#", "###", "..#", "##."],
        [' '] = ["..", "..", "..", "..", ".."], ['!'] = ["#", "#", "#", ".", "#"],
        ['?'] = ["##.", "..#", ".#.", "...", ".#."], ['.'] = [".", ".", ".", ".", "#"],
        [':'] = [".", "#", ".", "#", "."], ['-'] = ["...", "...", "###", "...", "..."],
        ['+'] = ["...", ".#.", "###", ".#.", "..."], ['/'] = ["..#", "..#", ".#.", "#..", "#.."],
        ['\''] = ["#", "#", ".", ".", "."], ['♪'] = [".##", ".#.", ".#.", "##.", "##."],
        ['♥'] = ["##.##", "#####", "#####", ".###.", "..#.."], ['→'] = ["..#.", "...#", "####", "...#", "..#."],
        // Not in the website's font; drawn in its style for timestamps and file names.
        ['['] = ["##", "#.", "#.", "#.", "##"], [']'] = ["##", ".#", ".#", ".#", "##"],
        ['_'] = ["...", "...", "...", "...", "###"], ['>'] = ["#..", ".#.", "..#", ".#.", "#.."],
        ['%'] = ["#.#", "..#", ".#.", "#..", "#.#"],
    }.ToDictionary(pair => pair.Key, pair => DoodleSprite.Parse(pair.Value));

    private static int fallbacks;

    /// <summary>How many characters have been drawn as '?' for want of a glyph; scenes keep it at zero.</summary>
    public static int FallbackCount => fallbacks;

    public static bool Has(char character) => Glyphs.ContainsKey(char.ToUpperInvariant(character));

    public static DoodleSprite Glyph(char character)
    {
        if (Glyphs.TryGetValue(char.ToUpperInvariant(character), out var glyph)) return glyph;
        Interlocked.Increment(ref fallbacks);
        return Glyphs['?'];
    }
}

/// <summary>Point generators for ink strokes, in units (doodleKit.js `shapes`).</summary>
public static class DoodleShapes
{
    public static (double X, double Y)[] Line(double x1, double y1, double x2, double y2)
    {
        var steps = Math.Max(2, (int)Math.Ceiling(Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1)) / 3));
        return Enumerable.Range(0, steps + 1).Select(i => (x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps)).ToArray();
    }

    public static (double X, double Y)[] Curve(double x1, double y1, double cx, double cy, double x2, double y2)
    {
        var steps = Math.Max(4, (int)Math.Ceiling((Math.Sqrt((cx - x1) * (cx - x1) + (cy - y1) * (cy - y1)) +
            Math.Sqrt((x2 - cx) * (x2 - cx) + (y2 - cy) * (y2 - cy))) / 3));
        return Enumerable.Range(0, steps + 1).Select(i =>
        {
            var t = (double)i / steps;
            var u = 1 - t;
            return (u * u * x1 + 2 * u * t * cx + t * t * x2, u * u * y1 + 2 * u * t * cy + t * t * y2);
        }).ToArray();
    }

    /// <summary>A hand-drawn loop: slightly more than one turn, so the ends overlap.</summary>
    public static (double X, double Y)[] Loop(double cx, double cy, double rx, double ry, double turns = 1.12, double start = -2.3)
    {
        var steps = (int)Math.Ceiling((rx + ry) * turns * Math.PI / 2.5);
        return Enumerable.Range(0, steps + 1).Select(i =>
        {
            var a = start + (double)i / steps * turns * Math.PI * 2;
            var swell = 1 + 0.06 * Math.Sin(a * 2 + 0.7);
            return (cx + Math.Cos(a) * rx * swell, cy + Math.Sin(a) * ry * swell);
        }).ToArray();
    }

    /// <summary>A rectangle drawn in one go, overshooting where it started.</summary>
    public static (double X, double Y)[] Box(double x, double y, double w, double h) =>
        [.. Line(x + 1.5, y - 0.3, x + w, y), .. Line(x + w, y, x + w + 0.3, y + h).Skip(1),
         .. Line(x + w + 0.3, y + h, x, y + h + 0.2).Skip(1), .. Line(x, y + h + 0.2, x - 0.2, y - 1).Skip(1)];

    /// <summary>A tick, as it is doodled.</summary>
    public static (double X, double Y)[] Check(double x, double y, double size = 1) =>
        [(x, y), (x + 2 * size, y + 3 * size), (x + 7 * size, y - 4 * size)];

    public static (double X, double Y)[] Squiggle(double x, double y, double w, double amp = 1.2, double waves = 3)
    {
        var steps = (int)Math.Ceiling(w / 1.5);
        return Enumerable.Range(0, steps + 1).Select(i => (x + w * i / steps, y + Math.Sin((double)i / steps * waves * Math.PI * 2) * amp)).ToArray();
    }
}

/// <summary>Timing helpers of the doodle kit: pixel motion is stepped on twelves, never eased.</summary>
public static class DoodleTime
{
    public static double Clamp01(double value) => value < 0 ? 0 : value > 1 ? 1 : value;

    /// <summary>Progress of t through the window [from, to], 0…1.</summary>
    public static double Seg(double t, double from, double to) => Clamp01((t - from) / (to - from));

    public static double EaseOut(double value) => 1 - Math.Pow(1 - value, 3);

    public static double OnTwelves(double t) => Math.Floor(t * 12) / 12;

    /// <summary>A sticker slapped down: overshoots, dips, settles, each as a held frame.</summary>
    public static double Slap(double t) => t <= 0 ? 0 : t < 0.08 ? 1.3 : t < 0.16 ? 0.9 : t < 0.24 ? 1.05 : 1;
}
