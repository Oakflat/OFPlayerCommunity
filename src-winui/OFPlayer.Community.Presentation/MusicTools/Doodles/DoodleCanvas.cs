namespace OFPlayer.WinUI.Core.MusicTools.Doodles;

/// <summary>Colour roles of the doodles, named as on ofplayer.org's homepage doodle tokens.</summary>
public enum DoodleColor : byte { Paper, Grid, Ink, Muted, Warm, Lime, Sky, Light, Dark, Shadow, Screen }

/// <summary>The website's doodle colours (of-home-tokens.css), light and dark, as straight ARGB.</summary>
public sealed class DoodlePalette
{
    private readonly uint[] colors;
    private DoodlePalette(uint[] colors) => this.colors = colors;

    public uint this[DoodleColor color] => colors[(int)color];

    public static DoodlePalette Light { get; } = new([0xFFFBF9F3, Argb(0.14, 32, 38, 41), 0xFF202629, 0xFFC3C8C6,
        0xFFEE5D2F, 0xFFD4EE58, 0xFF9DCDEA, 0xFFFFFFFF, 0xFF202629, 0xFF202629, 0xFF283136]);

    public static DoodlePalette Dark { get; } = new([0xFF1F2528, Argb(0.11, 240, 244, 245), 0xFFEEF1EF, 0xFF4C575C,
        0xFFFF7648, 0xFFCDE75E, 0xFF86C3E8, 0xFFF3F4EF, 0xFF1B2124, 0xFF0C1012, 0xFF11171A]);

    private static uint Argb(double alpha, byte r, byte g, byte b) =>
        ((uint)Math.Round(alpha * 255) << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
}

/// <summary>Options for a hand-drawn stroke; the defaults are the website kit's.</summary>
public sealed record InkOptions
{
    public int Id { get; init; } = 1;
    public double Width { get; init; } = 0.7;
    public DoodleColor Fill { get; init; } = DoodleColor.Ink;
    public double Progress { get; init; } = 1;
    public double Wobble { get; init; } = 0.3;
    public double[]? Dash { get; init; }
    public double Head { get; init; } = 2.6;
}

/// <summary>
/// A software port of ofplayer.org's doodle kit (src/utils/doodleKit.js). Pixel shapes sit on
/// whole device pixels of a stage measured in units; hand-drawn ink wobbles a few times a second.
/// Pixels are BGRA as little-endian 0xAARRGGBB, always opaque once <see cref="Paper"/> has run.
/// </summary>
public sealed class DoodleCanvas
{
    public const int BoilRate = 8;
    private const double DefaultWobble = 0.3;

    private int boil;
    private float[] mask = [];
    private uint[]? paper;
    private (int, int, int, int, int, DoodlePalette, bool)? paperKey;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Unit { get; private set; } = 1;
    public int OffsetX { get; private set; }
    public int OffsetY { get; private set; }
    public uint[] Pixels { get; private set; } = [];
    public DoodlePalette Palette { get; set; } = DoodlePalette.Light;

    /// <summary>Whether the paper has its dot grid; plain paper sits on a surface that is already paper-coloured.</summary>
    public bool Dots { get; set; } = true;

    /// <summary>Moves everything but the paper by whole units, as a picture lifts off its grid.</summary>
    public (int X, int Y) Shift { get; set; }

    public double ViewLeft => -(double)OffsetX / Unit - Shift.X;
    public double ViewTop => -(double)OffsetY / Unit - Shift.Y;
    public double ViewRight => ViewLeft + (double)Width / Unit;
    public double ViewBottom => ViewTop + (double)Height / Unit;

    /// <summary>The largest whole-pixel unit that fits the core in the box, and the core centred in it.</summary>
    public static (int Unit, int OffsetX, int OffsetY) Fit(int width, int height, int coreWidth, int coreHeight)
    {
        var unit = Math.Max(1, Math.Min(width / coreWidth, height / coreHeight));
        return (unit, (width - coreWidth * unit) / 2, (height - coreHeight * unit) / 2);
    }

    public void SetStage(int width, int height, int unit, int offsetX, int offsetY)
    {
        if (width <= 0 || height <= 0 || unit <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (width != Width || height != Height)
        {
            Pixels = new uint[width * height];
            mask = new float[width * height];
        }
        (Width, Height, Unit, OffsetX, OffsetY) = (width, height, unit, offsetX, offsetY);
    }

    public void Begin(double time) => boil = (int)Math.Floor(time * BoilRate);

    // JavaScript's Math.round: halves go up.
    public static int Round(double value) => (int)Math.Floor(value + 0.5);
    private double DeviceX(double unitX) => OffsetX + (unitX + Shift.X) * Unit;
    private double DeviceY(double unitY) => OffsetY + (unitY + Shift.Y) * Unit;

    // ── Device pixels ───────────────────────────────────────────────────────

    private void FillDevice(int x0, int y0, int x1, int y1, uint argb, double coverage = 1)
    {
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(Width, x1); y1 = Math.Min(Height, y1);
        if (x0 >= x1 || y0 >= y1 || coverage <= 0) return;
        if (argb >> 24 == 255 && coverage >= 1)
        {
            for (var y = y0; y < y1; y++) Array.Fill(Pixels, argb, y * Width + x0, x1 - x0);
            return;
        }
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++) Blend(y * Width + x, argb, coverage);
    }

    // Straight-alpha source-over, so a transparent stage keeps clean edges.
    private void Blend(int index, uint argb, double coverage)
    {
        var alpha = (argb >> 24) / 255.0 * coverage;
        if (alpha <= 0) return;
        if (alpha >= 1) { Pixels[index] = argb | 0xFF000000; return; }
        var dst = Pixels[index];
        var dstAlpha = (dst >> 24) / 255.0;
        var outAlpha = alpha + dstAlpha * (1 - alpha);
        uint Mix(int shift) => (uint)Math.Round((((argb >> shift) & 0xFF) * alpha + ((dst >> shift) & 0xFF) * dstAlpha * (1 - alpha)) / outAlpha);
        Pixels[index] = ((uint)Math.Round(255 * outAlpha) << 24) | (Mix(16) << 16) | (Mix(8) << 8) | Mix(0);
    }

    /// <summary>Clears to transparent, for a stage drawn over a surface of its own.</summary>
    public void Clear() => Array.Clear(Pixels);

    // A rectangle in units; edges land on the nearest device pixel.
    private void Rect(double x, double y, double w, double h, uint argb)
    {
        if (w < 0) { x += w; w = -w; }
        if (h < 0) { y += h; h = -h; }
        FillDevice(Round(DeviceX(x)), Round(DeviceY(y)), Round(DeviceX(x + w)), Round(DeviceY(y + h)), argb);
    }

    // ── Paper ───────────────────────────────────────────────────────────────

    /// <summary>Warm paper with a dot on every fourth unit, cached until the stage or colours change.</summary>
    public void Paper()
    {
        var key = (Width, Height, Unit, OffsetX, OffsetY, Palette, Dots);
        if (paper is null || paperKey != key)
        {
            paperKey = key;
            paper = new uint[Width * Height];
            Array.Fill(paper, Palette[DoodleColor.Paper]);
            var saved = Pixels;
            Pixels = paper;
            var size = Math.Max(1, Round(Unit / 2.0));
            var step = Unit * 4;
            var startX = OffsetX % step;
            var startY = OffsetY % step;
            for (var y = startY; Dots && y < Height; y += step)
                for (var x = startX; x < Width; x += step)
                    FillDevice(x, y, x + size, y + size, Palette[DoodleColor.Grid]);
            Pixels = saved;
        }
        Array.Copy(paper, Pixels, paper.Length);
    }

    // ── Pixel layer ─────────────────────────────────────────────────────────

    public void Px(double x, double y, double w, double h, DoodleColor fill) =>
        Rect(Round(x), Round(y), Round(w), Round(h), Palette[fill]);

    public void Frame(double x, double y, int w, int h, DoodleColor fill)
    {
        var (rx, ry) = (Round(x), Round(y));
        var argb = Palette[fill];
        Rect(rx, ry, w, 1, argb);
        Rect(rx, ry + h - 1, w, 1, argb);
        Rect(rx, ry + 1, 1, h - 2, argb);
        Rect(rx + w - 1, ry + 1, 1, h - 2, argb);
    }

    /// <summary>A pill with stepped pixel corners.</summary>
    public void Pill(double x, double y, double w, int h, DoodleColor fill)
    {
        var (rx, ry, rw) = (Round(x), Round(y), Round(w));
        int[] cut = h >= 7 ? [2, 1] : [1];
        for (var row = 0; row < h; row++)
        {
            var edge = Math.Min(row, h - 1 - row);
            var inset = edge < cut.Length ? cut[edge] : 0;
            Rect(rx + inset, ry + row, rw - inset * 2, 1, Palette[fill]);
        }
    }

    public void Circle(double cx, double cy, double r, DoodleColor fill)
    {
        for (var row = (int)Math.Floor(cy - r); row < (int)Math.Ceiling(cy + r); row++)
        {
            var dy = row + 0.5 - cy;
            var half = Round(Math.Sqrt(Math.Max(0, r * r - dy * dy)));
            if (half > 0) Rect(Round(cx) - half, row, half * 2, 1, Palette[fill]);
        }
    }

    /// <summary>Columns rising from a baseline, heights in units, one per column.</summary>
    public void Columns(double x, double baseline, int count, Func<int, double> heights, DoodleColor fill, int width = 1, int gap = 0)
    {
        for (var i = 0; i < count; i++)
        {
            var h = Round(heights(i));
            if (h > 0) Rect(Round(x) + i * (width + gap), Round(baseline) - h, width, h, Palette[fill]);
        }
    }

    // 4×4 ordered-dither thresholds, for pixel gradients and dissolves.
    private static readonly double[] BayerTable = new[] { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 }
        .Select(value => (value + 0.5) / 16).ToArray();
    public static double Bayer(double x, double y) => BayerTable[((int)y & 3) * 4 + ((int)x & 3)];

    public void Dither(double x, double y, int w, int h, Func<double, double, double> level, DoodleColor fill, int cell = 1)
    {
        var (rx, ry) = (Round(x), Round(y));
        for (var row = 0; row < h; row += cell)
            for (var col = 0; col < w; col += cell)
                if (Bayer(col / cell, row / cell) < level(col, row)) Rect(rx + col, ry + row, cell, cell, Palette[fill]);
    }

    /// <summary>Covers the view, or a region, cell by dithered cell: the pixel dissolve between loops.</summary>
    public void Dissolve(double progress, DoodleColor fill = DoodleColor.Paper, int cell = 3,
        (double X, double Y, double W, double H)? region = null)
    {
        if (progress <= 0) return;
        var (x, y, w, h) = region ?? (ViewLeft, ViewTop, ViewRight - ViewLeft, ViewBottom - ViewTop);
        var left = Math.Floor(x / cell) * cell;
        var top = Math.Floor(y / cell) * cell;
        for (var row = top; row < y + h; row += cell)
            for (var col = left; col < x + w; col += cell)
            {
                if (Bayer(col / cell, row / cell) >= progress) continue;
                var cx = Math.Max(col, x);
                var cy = Math.Max(row, y);
                Rect(cx, cy, Math.Min(col + cell, x + w) - cx, Math.Min(row + cell, y + h) - cy, Palette[fill]);
            }
    }

    /// <summary>Draws a sprite; columns reveals only its left part, the way a line is written.</summary>
    public void Sprite(DoodleSprite art, double x, double y, DoodleColor? tint = null, int scale = 1, int columns = int.MaxValue)
    {
        var (rx, ry) = (Round(x), Round(y));
        foreach (var run in art.Runs)
        {
            var length = Math.Min(run.Length, columns - run.X);
            if (length > 0) Rect(rx + run.X * scale, ry + run.Y * scale, length * scale, scale, Palette[tint ?? run.Color]);
        }
    }

    /// <summary>A shape's riso-style offset: the same silhouette printed slightly off register.</summary>
    public void Offset(double x, double y, double w, double h, DoodleColor fill, int shift = 2) =>
        Px(x + shift, y + shift, w, h, fill);

    public static int TextWidth(string text, int scale = 1)
    {
        var width = -1;
        foreach (var character in text) width += DoodleFont.Glyph(character).Width + 1;
        return Math.Max(0, width) * scale;
    }

    public enum Align { Left, Center, Right }

    /// <summary>Pixel text in the 3×5 font; count reveals only the first characters, like typing.</summary>
    public int Text(string text, double x, double y, DoodleColor fill, int scale = 1, Align align = Align.Left, int count = int.MaxValue)
    {
        var width = TextWidth(text, scale);
        var cursor = Round(align == Align.Center ? x - width / 2.0 : align == Align.Right ? x - width : x);
        var top = Round(y);
        var shown = 0;
        foreach (var character in text)
        {
            if (shown++ >= count) break;
            var art = DoodleFont.Glyph(character);
            foreach (var run in art.Runs) Rect(cursor + run.X * scale, top + run.Y * scale, run.Length * scale, scale, Palette[fill]);
            cursor += (art.Width + 1) * scale;
        }
        return width;
    }

    // ── Ink layer ───────────────────────────────────────────────────────────

    // Pseudo-random -1…1 from a stroke, point, boil frame and axis (the website's hash).
    private static double Noise(int id, int index, int frame, int axis)
    {
        var s = Math.Sin(id * 127.1 + index * 311.7 + frame * 74.7 + axis * 19.3) * 43758.5453;
        return (s - Math.Floor(s)) * 2 - 1;
    }

    /// <summary>A hand-drawn stroke; each point wobbles with the boil frame, progress draws it on.</summary>
    public IReadOnlyList<(double X, double Y)>? Ink(IReadOnlyList<(double X, double Y)> points, InkOptions? options = null)
    {
        options ??= new InkOptions();
        if (options.Progress <= 0 || points.Count < 2) return null;
        var path = new List<(double X, double Y)>(points.Count);
        for (var i = 0; i < points.Count; i++)
            path.Add((points[i].X + options.Wobble * Noise(options.Id, i, boil, 0), points[i].Y + options.Wobble * Noise(options.Id, i, boil, 1)));
        if (options.Progress < 1)
        {
            var lengths = new double[path.Count];
            for (var i = 1; i < path.Count; i++)
                lengths[i] = lengths[i - 1] + Math.Sqrt(Square(path[i].X - path[i - 1].X) + Square(path[i].Y - path[i - 1].Y));
            var target = lengths[^1] * options.Progress;
            var end = Array.FindIndex(lengths, length => length >= target);
            if (end < 1) return null;
            var (ax, ay) = path[end - 1];
            var (bx, by) = path[end];
            var span = lengths[end] - lengths[end - 1];
            var part = (target - lengths[end - 1]) / (span == 0 ? 1 : span);
            path = [.. path.Take(end), (ax + (bx - ax) * part, ay + (by - ay) * part)];
        }
        // The website strokes through midpoints with quadratic curves; flatten them here.
        var flat = new List<(double X, double Y)> { path[0] };
        var current = path[0];
        for (var i = 1; i < path.Count - 1; i++)
        {
            var control = path[i];
            var mid = ((path[i].X + path[i + 1].X) / 2, (path[i].Y + path[i + 1].Y) / 2);
            for (var step = 1; step <= 4; step++)
            {
                var t = step / 4.0;
                var u = 1 - t;
                flat.Add((u * u * current.X + 2 * u * t * control.X + t * t * mid.Item1, u * u * current.Y + 2 * u * t * control.Y + t * t * mid.Item2));
            }
            current = mid;
        }
        flat.Add(path[^1]);
        Stroke(flat, options.Width, Palette[options.Fill], options.Dash);
        return path;
    }

    private static double Square(double value) => value * value;

    private void Stroke(List<(double X, double Y)> units, double width, uint argb, double[]? dash)
    {
        var device = units.Select(point => (X: DeviceX(point.X), Y: DeviceY(point.Y))).ToList();
        var radius = width * Unit / 2;
        int minX = Width, minY = Height, maxX = -1, maxY = -1;
        void Segment((double X, double Y) a, (double X, double Y) b)
        {
            var x0 = Math.Max(0, (int)Math.Floor(Math.Min(a.X, b.X) - radius - 1));
            var x1 = Math.Min(Width - 1, (int)Math.Ceiling(Math.Max(a.X, b.X) + radius + 1));
            var y0 = Math.Max(0, (int)Math.Floor(Math.Min(a.Y, b.Y) - radius - 1));
            var y1 = Math.Min(Height - 1, (int)Math.Ceiling(Math.Max(a.Y, b.Y) + radius + 1));
            if (x0 > x1 || y0 > y1) return;
            (minX, minY, maxX, maxY) = (Math.Min(minX, x0), Math.Min(minY, y0), Math.Max(maxX, x1), Math.Max(maxY, y1));
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var lengthSquared = dx * dx + dy * dy;
            for (var y = y0; y <= y1; y++)
                for (var x = x0; x <= x1; x++)
                {
                    var px = x + 0.5 - a.X;
                    var py = y + 0.5 - a.Y;
                    var t = lengthSquared == 0 ? 0 : Math.Clamp((px * dx + py * dy) / lengthSquared, 0, 1);
                    var distance = Math.Sqrt(Square(px - t * dx) + Square(py - t * dy));
                    var coverage = (float)Math.Clamp(radius + 0.5 - distance, 0, 1);
                    var index = y * Width + x;
                    if (coverage > mask[index]) mask[index] = coverage;
                }
        }
        if (dash is { Length: >= 2 })
        {
            // Walk the path, keeping only the "on" stretches of the pattern.
            var pattern = dash.Select(length => length * Unit).ToArray();
            var slot = 0;
            var left = pattern[0];
            for (var i = 1; i < device.Count; i++)
            {
                var a = device[i - 1];
                var b = device[i];
                var length = Math.Sqrt(Square(b.X - a.X) + Square(b.Y - a.Y));
                var done = 0.0;
                while (length - done > 1e-9)
                {
                    var take = Math.Min(left, length - done);
                    if (slot % 2 == 0)
                    {
                        var from = done / length;
                        var to = (done + take) / length;
                        Segment((a.X + (b.X - a.X) * from, a.Y + (b.Y - a.Y) * from), (a.X + (b.X - a.X) * to, a.Y + (b.Y - a.Y) * to));
                    }
                    done += take;
                    left -= take;
                    if (left <= 1e-9) { slot = (slot + 1) % pattern.Length; left = pattern[slot]; }
                }
            }
        }
        else
        {
            for (var i = 1; i < device.Count; i++) Segment(device[i - 1], device[i]);
        }
        if (maxX < 0) return;
        for (var y = minY; y <= maxY; y++)
            for (var x = minX; x <= maxX; x++)
            {
                var index = y * Width + x;
                var coverage = mask[index];
                if (coverage <= 0) continue;
                Blend(index, argb, coverage);
                mask[index] = 0;
            }
    }

    /// <summary>A stroke with an arrowhead once it has been drawn all the way.</summary>
    public void Arrow(IReadOnlyList<(double X, double Y)> points, InkOptions? options = null)
    {
        options ??= new InkOptions();
        var path = Ink(points, options);
        if (path is null || options.Progress < 0.98) return;
        var (x, y) = path[^1];
        var (px, py) = path[Math.Max(0, path.Count - 3)];
        var angle = Math.Atan2(y - py, x - px);
        foreach (var side in new[] { -1, 1 })
        {
            var a = angle + Math.PI - side * 0.5;
            Ink(DoodleShapes.Line(x, y, x + Math.Cos(a) * options.Head, y + Math.Sin(a) * options.Head),
                options with { Id = options.Id + side * 7, Dash = null, Progress = 1 });
        }
    }

    /// <summary>Four short strokes around a point: a doodled glint.</summary>
    public void Sparkle(double cx, double cy, double r, InkOptions? options = null)
    {
        options ??= new InkOptions();
        for (var k = 0; k < 4; k++)
        {
            var a = k * Math.PI / 2 + 0.2;
            Ink(DoodleShapes.Line(cx + Math.Cos(a) * r * 0.45, cy + Math.Sin(a) * r * 0.45, cx + Math.Cos(a) * r, cy + Math.Sin(a) * r),
                options with { Id = options.Id + k * 3 });
        }
    }

    /// <summary>A highlighter swipe behind a line of text.</summary>
    public void Marker(double x, double y, double w, double progress = 1, DoodleColor fill = DoodleColor.Lime) =>
        Ink(DoodleShapes.Line(x, y + 0.4, x + w, y - 0.4),
            new InkOptions { Id = Round(x * 3 + y), Width = 5.5, Fill = fill, Progress = progress, Wobble = 0.15 });

    // ── Print layer ─────────────────────────────────────────────────────────

    /// <summary>A die-cut sticker centred on (x, y), with a hard printed shadow.</summary>
    public void Sticker(double x, double y, string text, DoodleColor face = DoodleColor.Lime, double angle = 0, double scale = 1)
    {
        if (scale <= 0) return;
        var w = TextWidth(text) + 6.0;
        const double h = 9;
        var textX = Round(-w / 2 + 3);
        var textY = Round(-h / 2 + 2);
        var cells = TextCells(text);
        FillLocal(x, y, angle, scale, w / 2 + 2.2, h / 2 + 2.2, (lx, ly) =>
        {
            var cx = (int)Math.Floor(lx - textX);
            var cy = (int)Math.Floor(ly - textY);
            if (cy >= 0 && cy < 5 && cx >= 0 && cx < cells.GetLength(1) && cells[cy, cx]) return DoodleColor.Dark;
            if (InRoundRect(lx, ly, -w / 2, -h / 2, w, h, 1.8)) return face;
            if (InRoundRect(lx, ly, -w / 2 - 0.9, -h / 2 - 0.9, w + 1.8, h + 1.8, 2.8)) return DoodleColor.Light;
            if (InRoundRect(lx, ly, -w / 2 + 1, -h / 2 + 1, w, h, 2)) return DoodleColor.Shadow;
            return null;
        });
    }

    /// <summary>A strip of translucent tape with torn, zigzag ends.</summary>
    public void Tape(double x, double y, double w, double angle = 0, DoodleColor fill = DoodleColor.Sky)
    {
        const double h = 3.6;
        var polygon = new List<(double X, double Y)> { (-w / 2, -h / 2), (w / 2, -h / 2) };
        for (var k = 1; k <= 4; k++) polygon.Add((w / 2 + (k % 2 == 1 ? 0.7 : 0), -h / 2 + h * k / 4));
        polygon.Add((-w / 2, h / 2));
        for (var k = 3; k >= 0; k--) polygon.Add((-w / 2 + (k % 2 == 1 ? -0.7 : 0), -h / 2 + h * k / 4));
        FillLocal(x, y, angle, 1, w / 2 + 1, h / 2 + 1, (lx, ly) => InPolygon(polygon, lx, ly) ? fill : null, 0.72);
    }

    private static bool[,] TextCells(string text)
    {
        var cells = new bool[5, Math.Max(1, TextWidth(text))];
        var cursor = 0;
        foreach (var character in text)
        {
            var art = DoodleFont.Glyph(character);
            foreach (var run in art.Runs)
                for (var i = 0; i < run.Length; i++) cells[run.Y, cursor + run.X + i] = true;
            cursor += art.Width + 1;
        }
        return cells;
    }

    // Fills a rotated, scaled local frame by sampling it three by three in every device pixel.
    private void FillLocal(double x, double y, double angle, double scale, double halfWidth, double halfHeight,
        Func<double, double, DoodleColor?> colorAt, double alpha = 1)
    {
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        var extentX = (Math.Abs(cos) * halfWidth + Math.Abs(sin) * halfHeight) * scale;
        var extentY = (Math.Abs(sin) * halfWidth + Math.Abs(cos) * halfHeight) * scale;
        var x0 = Math.Max(0, (int)Math.Floor(DeviceX(x - extentX)));
        var x1 = Math.Min(Width - 1, (int)Math.Ceiling(DeviceX(x + extentX)));
        var y0 = Math.Max(0, (int)Math.Floor(DeviceY(y - extentY)));
        var y1 = Math.Min(Height - 1, (int)Math.Ceiling(DeviceY(y + extentY)));
        for (var py = y0; py <= y1; py++)
            for (var px = x0; px <= x1; px++)
            {
                double r = 0, g = 0, b = 0;
                var hits = 0;
                for (var sy = 0; sy < 3; sy++)
                    for (var sx = 0; sx < 3; sx++)
                    {
                        var ux = (px + (sx + 0.5) / 3 - OffsetX) / Unit - Shift.X - x;
                        var uy = (py + (sy + 0.5) / 3 - OffsetY) / Unit - Shift.Y - y;
                        var lx = (ux * cos + uy * sin) / scale;
                        var ly = (-ux * sin + uy * cos) / scale;
                        if (colorAt(lx, ly) is not DoodleColor color) continue;
                        var argb = Palette[color];
                        r += (argb >> 16) & 0xFF; g += (argb >> 8) & 0xFF; b += argb & 0xFF;
                        hits++;
                    }
                if (hits == 0) continue;
                var average = 0xFF000000 | ((uint)Math.Round(r / hits) << 16) | ((uint)Math.Round(g / hits) << 8) | (uint)Math.Round(b / hits);
                Blend(py * Width + px, average, hits / 9.0 * alpha);
            }
    }

    private static bool InRoundRect(double px, double py, double x, double y, double w, double h, double radius)
    {
        if (px < x || py < y || px > x + w || py > y + h) return false;
        var cx = Math.Clamp(px, x + radius, x + w - radius);
        var cy = Math.Clamp(py, y + radius, y + h - radius);
        return Square(px - cx) + Square(py - cy) <= radius * radius;
    }

    private static bool InPolygon(List<(double X, double Y)> polygon, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var (xi, yi) = polygon[i];
            var (xj, yj) = polygon[j];
            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
        }
        return inside;
    }
}
