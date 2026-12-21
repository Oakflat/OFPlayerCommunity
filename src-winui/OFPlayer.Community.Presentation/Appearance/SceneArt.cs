using System.Globalization;
using System.Text;
using System.Text.Json;

namespace OFPlayer.WinUI.Core.Appearance;

/// <summary>The ofplayer.org seasons, in the order the website lists them.</summary>
public enum SceneSeason { Spring, Summer, Autumn, Winter, Christmas }

/// <summary>How the field stands in a season: stalk height, ear size, open flowers, snow depth and fir growth, each 0–1.</summary>
public sealed record SceneLook(double Growth, double Ears, double Flowers, double Snow, double Firs = 0);

/// <summary>A season's colours (ARGB) and layer opacities, taken from the website's scene tokens.</summary>
public sealed record ScenePalette(IReadOnlyDictionary<string, uint> Colors, double CanopyOpacity, double TreeOpacity,
    double TreeSnow, double FieldBackOpacity)
{
    public uint this[string name] => Colors[name];
}

public sealed record SceneTreePart(int Color, string Data);
public sealed record SceneTreeLightGroup(string Halo, string Glow, string Core);
public sealed record SceneTreeOrnaments(string Strings, IReadOnlyList<SceneTreePart> Baubles, string Shine);

/// <summary>The maple as finished path data in its own view box; the trunk stands at x = 0, y = 0.</summary>
public sealed record SceneTree(double MinX, double MinY, double Width, double Height, double Origin,
    string Bark, string Joints, string Twigs, string Snow, IReadOnlyList<SceneTreePart> Back, IReadOnlyList<SceneTreePart> Front)
{
    public IReadOnlyList<SceneTreeLightGroup> Lights { get; init; } = [];
    public SceneTreeOrnaments Ornaments { get; init; } = new("", [], "");
}

/// <summary>
/// One row of the wheat field as the website lays it out. Stalks are
/// [x, dx, h, colour, ear length, awn lengths…] and grass blades
/// [x, dx, h, width, flower rank or -1, flower colour, flower size, flower turn],
/// in field units with the seam at x = 0. Stalks and grass are mirrored to the right.
/// Each half has its own firs: [x, height, width, tiers, rank, four (u, v) light pairs],
/// with x measured in left-half coordinates for both halves.
/// </summary>
public sealed record SceneRow(string Key, double StalkWidth, double EarWidth, int Awns, double[] Stalks, double[] Grass)
{
    public const int FirStride = 13;
    public double[] FirsLeft { get; init; } = [];
    public double[] FirsRight { get; init; } = [];
    public int StalkStride => 5 + Awns;
    public int StalkCount => Stalks.Length / StalkStride;
}

/// <summary>A row drawn at rest, as path data. Stems and awns are strokes; the rest are fills.</summary>
public sealed record SceneRowShapes(string Stems, double StemWidth, IReadOnlyDictionary<int, string> Ears, string Awns,
    string Grass, IReadOnlyDictionary<int, string> Flowers, string FlowerCenters, string Drift, string DriftEdge);

public sealed record SceneFirShapes(string Foliage, string Snow, string LightGlows, string LightCores);

/// <summary>
/// The website's home scene for the native apps: the same maple, wheat field and
/// season colours, exported by <c>scripts/export-scene-art.mjs</c>. The field is
/// drawn here at rest, the way wheatField.js draws it when no wind blows.
/// </summary>
public sealed class SceneArt
{
    public const double AwnWidth = 0.8;
    // wheatField.js: grass keeps more of its height than the stalks, flowers open
    // over a quarter of the season, snow drifts reach 30 % of the field height.
    private const double GrassGrowth = 0.55;
    private const double FlowerOpening = 0.25;
    private const double DriftDepth = 0.3;

    private readonly Dictionary<SceneSeason, SceneLook> looks;
    private readonly Dictionary<(SceneSeason, bool), ScenePalette> palettes;

    private SceneArt(Dictionary<SceneSeason, SceneLook> looks, Dictionary<(SceneSeason, bool), ScenePalette> palettes,
        SceneTree tree, double fieldHeight, double half, IReadOnlyList<SceneRow> rows, JsonElement check)
    {
        this.looks = looks;
        this.palettes = palettes;
        Tree = tree;
        FieldHeight = fieldHeight;
        Half = half;
        Rows = rows;
        Check = check;
    }

    public SceneTree Tree { get; }
    /// <summary>The field's height in field units; the apps scale the field to their own height.</summary>
    public double FieldHeight { get; }
    /// <summary>How far the exported field reaches left of the seam (and, mirrored, to the right).</summary>
    public double Half { get; }
    /// <summary>Back, mid and front, drawn in that order.</summary>
    public IReadOnlyList<SceneRow> Rows { get; }
    /// <summary>What the website itself drew for one front-row plant, for tests.</summary>
    public JsonElement Check { get; }

    public SceneLook Look(SceneSeason season) => looks[season];
    public ScenePalette Palette(SceneSeason season, bool dark) => palettes[(season, dark)];

    private static SceneArt? embedded;
    /// <summary>The copy embedded in this library.</summary>
    public static SceneArt Embedded
    {
        get
        {
            if (embedded is { } art) return art;
            using var stream = typeof(SceneArt).Assembly.GetManifestResourceStream("OFPlayer.WinUI.Core.Appearance.SceneArt.json")
                ?? throw new InvalidOperationException("scene art missing");
            return embedded = Parse(stream);
        }
    }

    /// <summary>seasons.js: northern-hemisphere seasons; December up to Boxing Day is Christmas.</summary>
    public static SceneSeason SeasonFor(DateTime local) => local.Month switch
    {
        12 => local.Day <= 26 ? SceneSeason.Christmas : SceneSeason.Winter,
        1 or 2 => SceneSeason.Winter,
        3 or 4 or 5 => SceneSeason.Spring,
        6 or 7 or 8 => SceneSeason.Summer,
        _ => SceneSeason.Autumn,
    };

    public static SceneArt Parse(Stream json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var looks = new Dictionary<SceneSeason, SceneLook>();
        var palettes = new Dictionary<(SceneSeason, bool), ScenePalette>();
        foreach (var season in Enum.GetValues<SceneSeason>())
        {
            var key = season.ToString().ToLowerInvariant();
            var look = root.GetProperty("looks").GetProperty(key);
            looks[season] = new(look.GetProperty("growth").GetDouble(), look.GetProperty("ears").GetDouble(),
                look.GetProperty("flowers").GetDouble(), look.GetProperty("snow").GetDouble(),
                look.TryGetProperty("firs", out var firs) ? firs.GetDouble() : 0);
            foreach (var dark in new[] { false, true })
            {
                var value = root.GetProperty("palettes").GetProperty(dark ? "dark" : "light").GetProperty(key);
                var colors = value.GetProperty("colors").EnumerateObject().ToDictionary(c => c.Name,
                    c => uint.Parse(c.Value.GetString()!.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                palettes[(season, dark)] = new(colors, value.GetProperty("canopyOpacity").GetDouble(),
                    value.GetProperty("treeOpacity").GetDouble(), value.GetProperty("treeSnow").GetDouble(),
                    value.GetProperty("fieldBackOpacity").GetDouble());
            }
        }
        var tree = root.GetProperty("tree");
        var box = tree.GetProperty("viewBox").EnumerateArray().Select(v => v.GetDouble()).ToArray();
        static List<SceneTreePart> Parts(JsonElement list) =>
            list.EnumerateArray().Select(p => new SceneTreePart(p.GetProperty("color").GetInt32(), p.GetProperty("d").GetString()!)).ToList();
        var sceneTree = new SceneTree(box[0], box[1], box[2], box[3], tree.GetProperty("origin").GetDouble(),
            tree.GetProperty("bark").GetString()!, tree.GetProperty("joints").GetString()!, tree.GetProperty("twigs").GetString()!, tree.GetProperty("snow").GetString()!,
            Parts(tree.GetProperty("back")), Parts(tree.GetProperty("front")))
        {
            Lights = tree.TryGetProperty("lights", out var lights)
                ? lights.EnumerateArray().Select(group => new SceneTreeLightGroup(group.GetProperty("halo").GetString()!,
                    group.GetProperty("glow").GetString()!, group.GetProperty("core").GetString()!)).ToList()
                : [],
            Ornaments = tree.TryGetProperty("ornaments", out var ornaments)
                ? new(ornaments.GetProperty("strings").GetString()!, Parts(ornaments.GetProperty("baubles")), ornaments.GetProperty("shine").GetString()!)
                : new("", [], ""),
        };
        var field = root.GetProperty("field");
        static double[] Numbers(JsonElement list) => list.EnumerateArray().Select(v => v.GetDouble()).ToArray();
        var rows = field.GetProperty("rows").EnumerateArray().Select(row => new SceneRow(row.GetProperty("key").GetString()!,
            row.GetProperty("stalkWidth").GetDouble(), row.GetProperty("earWidth").GetDouble(), row.GetProperty("awns").GetInt32(),
            Numbers(row.GetProperty("stalks")), Numbers(row.GetProperty("grass")))
        {
            FirsLeft = row.TryGetProperty("firsLeft", out var left) ? Numbers(left) : [],
            FirsRight = row.TryGetProperty("firsRight", out var right) ? Numbers(right) : [],
        }).ToList();
        return new(looks, palettes, sceneTree, field.GetProperty("height").GetDouble(), field.GetProperty("half").GetDouble(),
            rows, root.GetProperty("check").Clone());
    }

    /// <summary>
    /// The row's left half at rest in field units: seam at x = 0, ground at y = 0,
    /// up is negative. Draw it again mirrored about the seam for the right half.
    /// </summary>
    public SceneRowShapes Draw(SceneRow row, SceneLook look, bool withDrift)
    {
        var stems = new PathText();
        var awns = new PathText();
        var ears = new Dictionary<int, PathText>();
        var stride = row.StalkStride;
        for (var i = 0; i < row.Stalks.Length; i += stride)
        {
            var s = row.Stalks.AsSpan(i, stride);
            var (x, y, cx, cy) = Stem(s, look.Growth);
            stems.Move(s[0], 0).Quad(cx, cy, x, y);
            var size = look.Ears;
            if (size < 0.03) continue;
            var length = double.Hypot(x - cx, y - cy);
            if (length == 0) length = 1;
            var ax = (x - cx) / length;
            var ay = (y - cy) / length;
            var color = (int)s[3];
            if (!ears.TryGetValue(color, out var ear)) ears[color] = ear = new PathText();
            var first = true;
            foreach (var (across, along) in EarOutline(s[4], row.EarWidth))
            {
                var w = across * size;
                var a = along * size;
                var px = x + ax * a - ay * w;
                var py = y + ay * a + ax * w;
                if (first) ear.Move(px, py); else ear.Line(px, py);
                first = false;
            }
            ear.Close();
            // Awns fan out from the ear's tip, spread 0.35 rad apart.
            var tip = (s[4] + 3) * size;
            var ex = x + ax * tip;
            var ey = y + ay * tip;
            for (var a = 0; a < row.Awns; a++)
            {
                var spread = (a - (row.Awns - 1) / 2.0) * 0.35;
                var (sin, cos) = Math.SinCos(spread);
                var reach = s[5 + a] * size;
                awns.Move(ex, ey).Line(ex + (ax * cos - ay * sin) * reach, ey + (ay * cos + ax * sin) * reach);
            }
        }

        var grass = new PathText();
        var flowers = new Dictionary<int, PathText>();
        var centers = new PathText();
        var grown = GrassGrowth + (1 - GrassGrowth) * look.Growth;
        for (var i = 0; i + 8 <= row.Grass.Length; i += 8)
        {
            var g = row.Grass.AsSpan(i, 8);
            var lean = g[1] * grown;
            var h = g[2] * grown;
            var w = g[3];
            // Up one edge to the tip and back down the other.
            grass.Move(g[0], 0).Quad(g[0] + lean * 0.3, -h * 0.6, g[0] + lean, -h)
                .Quad(g[0] + lean * 0.3 + w, -h * 0.55, g[0] + w, 0).Close();
            if (g[4] < 0) continue;
            var open = Smooth((look.Flowers - g[4]) / FlowerOpening);
            if (open <= 0.02) continue;
            var color = (int)g[5];
            if (!flowers.TryGetValue(color, out var petals)) flowers[color] = petals = new PathText();
            var r = g[6] * open;
            for (var k = 0; k < 5; k++)
            {
                var (sin, cos) = Math.SinCos(g[7] + k * Math.PI * 2 / 5);
                petals.Circle(g[0] + lean + cos * r * 0.62, -h + sin * r * 0.62, r * 0.5);
            }
            centers.Circle(g[0] + lean, -h, g[6] * open * 0.32);
        }

        var drift = new PathText();
        var driftEdge = new PathText();
        if (withDrift && look.Snow >= 0.005)
        {
            // Soft drifts along the ground; the website varies them across the window, here across the half.
            const double step = 16;
            var deepest = FieldHeight * DriftDepth * Smooth(look.Snow);
            drift.Move(step, 2);
            for (var x = step; x >= -Half - step; x -= step)
            {
                var swell = 0.74 + 0.26 * (0.6 * Math.Sin(x / 113 + 0.7) + 0.4 * Math.Sin(x / 47 + 2.1));
                drift.Line(x, -deepest * swell);
                if (x == step) driftEdge.Move(x, -deepest * swell); else driftEdge.Line(x, -deepest * swell);
            }
            drift.Line(-Half - step, 2).Close();
        }

        return new(stems.ToString(), row.StalkWidth, ears.ToDictionary(e => e.Key, e => e.Value.ToString()), awns.ToString(),
            grass.ToString(), flowers.ToDictionary(f => f.Key, f => f.Value.ToString()), centers.ToString(),
            drift.ToString(), driftEdge.ToString());
    }

    /// <summary>Draws one half's firs at rest in field units. Mirror the right half when placing it.</summary>
    public SceneFirShapes DrawFirs(double[] firs, double firAmount)
    {
        if (firAmount < 0.005 || firs.Length == 0) return new("", "", "", "");

        var foliage = new PathText();
        var snow = new PathText();
        var lightGlows = new PathText();
        var lightCores = new PathText();
        for (var i = 0; i + SceneRow.FirStride <= firs.Length; i += SceneRow.FirStride)
        {
            var fir = firs.AsSpan(i, SceneRow.FirStride);
            var rise = Smooth((firAmount - fir[4]) / 0.4);
            if (rise < 0.02) continue;

            var x = fir[0];
            var height = fir[1] * rise;
            var half = fir[2] * (0.5 + 0.5 * rise) / 2;
            var tiers = (int)fir[3];
            for (var k = 0; k < tiers; k++)
            {
                var f = k / (double)tiers;
                var bottom = -height * (0.1 + 0.6 * f);
                var apex = -height * (0.46 + 0.54 * (k + 1) / tiers);
                var spread = half * (1 - 0.72 * f);
                foliage.Move(x, apex).Line(x + spread, bottom).Quad(x, bottom - height * 0.06, x - spread, bottom).Close();

                var drop = (bottom - apex) * 0.42;
                var snowSpread = spread * 0.42;
                snow.Move(x, apex).Line(x + snowSpread, apex + drop)
                    .Quad(x, apex + drop * 0.7, x - snowSpread, apex + drop).Close();
            }

            var glow = Smooth((rise - 0.7) / 0.3);
            if (glow > 0)
            {
                for (var light = 5; light < SceneRow.FirStride; light += 2)
                {
                    var lx = x + fir[light] * half * 2;
                    var ly = -fir[light + 1] * height;
                    lightGlows.Circle(lx, ly, 2.8);
                    lightCores.Circle(lx, ly, 1.1);
                }
            }
        }

        return new(foliage.ToString(), snow.ToString(), lightGlows.ToString(), lightCores.ToString());
    }

    /// <summary>A stalk's tip (x, y) and its stem's control point at rest.</summary>
    internal static (double X, double Y, double Cx, double Cy) Stem(ReadOnlySpan<double> stalk, double growth)
    {
        var tipX = stalk[1] * growth;
        var tipY = -stalk[2] * growth;
        // The lower stem bends less than the top, as a stalk anchored in the ground.
        return (stalk[0] + tipX, tipY, stalk[0] + tipX * 0.25, tipY * 0.55);
    }

    /// <summary>
    /// wheatField.js earShape: (across, along) from the top of the stalk. Grains
    /// alternate along both sides and the outline tapers to a point.
    /// </summary>
    internal static IEnumerable<(double Across, double Along)> EarOutline(double length, double width)
    {
        const int steps = 6;
        (double, double) Point(int k, int sign)
        {
            var t = (double)k / steps;
            var bump = (k + (sign > 0 ? 0 : 1)) % 2 == 1 ? 0.72 : 1;
            return (width / 2 * Math.Pow(Math.Sin(Math.PI * (0.18 + 0.82 * t)), 0.7) * bump * sign, length * t);
        }
        for (var k = 0; k <= steps; k++) yield return Point(k, 1);
        yield return (0, length + 3);
        for (var k = steps; k >= 0; k--) yield return Point(k, -1);
    }

    private static double Smooth(double t) => t <= 0 ? 0 : t >= 1 ? 1 : t * t * (3 - 2 * t);

    private sealed class PathText
    {
        private readonly StringBuilder text = new();
        private PathText Add(char command, params ReadOnlySpan<double> values)
        {
            text.Append(command);
            for (var i = 0; i < values.Length; i++)
            {
                if (i > 0) text.Append(' ');
                text.Append(Math.Round(values[i], 2).ToString(CultureInfo.InvariantCulture));
            }
            return this;
        }
        public PathText Move(double x, double y) => Add('M', x, y);
        public PathText Line(double x, double y) => Add('L', x, y);
        public PathText Quad(double cx, double cy, double x, double y) => Add('Q', cx, cy, x, y);
        public PathText Close() { text.Append('Z'); return this; }
        public PathText Circle(double x, double y, double r)
        {
            if (r <= 0) return this;
            Add('M', x - r, y);
            Add('A', r, r, 0, 1, 0, x + r, y);
            return Add('A', r, r, 0, 1, 0, x - r, y).Close();
        }
        public override string ToString() => text.ToString();
    }
}
