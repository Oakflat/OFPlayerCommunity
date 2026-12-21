using System.Globalization;
using static OFPlayer.WinUI.Core.MusicTools.Doodles.DoodleTime;
using C = OFPlayer.WinUI.Core.MusicTools.Doodles.DoodleColor;

namespace OFPlayer.WinUI.Core.MusicTools.Doodles;

/// <summary>A looping doodle: drawn at time t on a core of units; poster is the still shown without motion.</summary>
public sealed record DoodleScene(string Id, double Duration, double Poster, int CoreWidth, int CoreHeight, Action<DoodleCanvas, double> Draw)
{
    public void Render(DoodleCanvas canvas, double t)
    {
        canvas.Shift = (0, 0);
        canvas.Begin(t);
        Draw(canvas, t);
    }
}

/// <summary>
/// The music tools' doodles in the website's style. Each tool has a demo, a 160×90 loop that shows
/// what the tool does, and a glyph, its 25×15 picture from ofplayer.org/tools that moves on hover
/// and rests on exactly the website's still.
/// </summary>
public static class ToolDoodles
{
    public const int DemoWidth = 160;
    public const int DemoHeight = 90;
    public const int GlyphWidth = 25;
    public const int GlyphHeight = 15;

    private static readonly Dictionary<string, DoodleScene> Demos = new DoodleScene[]
    {
        new("lrc-offset", 9, 5.2, DemoWidth, DemoHeight, LrcOffset),
        new("lrc-validator", 9, 6.4, DemoWidth, DemoHeight, LrcValidator),
        new("lrc-to-srt", 8.5, 6.2, DemoWidth, DemoHeight, (k, t) => Conversion(k, t, toSrt: true)),
        new("srt-to-lrc", 8.5, 6.2, DemoWidth, DemoHeight, (k, t) => Conversion(k, t, toSrt: false)),
        new("audio-metadata-viewer", 9, 5.6, DemoWidth, DemoHeight, Metadata),
        new("filename-normalizer", 9, 6.0, DemoWidth, DemoHeight, Normalizer),
        new("spectrum-viewer", 8, 4.2, DemoWidth, DemoHeight, Spectrum),
        new("lossless-detector", 9, 5.6, DemoWidth, DemoHeight, Lossless),
        new("loudness-scanner", 9, 5.4, DemoWidth, DemoHeight, Loudness),
        new("cue-splitter", 9, 5.6, DemoWidth, DemoHeight, CueSplitter),
        new("audio-converter", 9, 5.8, DemoWidth, DemoHeight, Converter),
    }.ToDictionary(scene => scene.Id);

    private static readonly Dictionary<string, DoodleScene> Glyphs = new DoodleScene[]
    {
        new("lrc-offset", 1.6, 1.6, GlyphWidth, GlyphHeight, GlyphOffset),
        new("lrc-validator", 1.8, 1.8, GlyphWidth, GlyphHeight, GlyphValidator),
        new("lrc-to-srt", 1.6, 1.6, GlyphWidth, GlyphHeight, (k, t) => GlyphConvert(k, t, "LRC", "SRT")),
        new("srt-to-lrc", 1.6, 1.6, GlyphWidth, GlyphHeight, (k, t) => GlyphConvert(k, t, "SRT", "LRC")),
        new("audio-metadata-viewer", 1.6, 1.6, GlyphWidth, GlyphHeight, GlyphMetadata),
        new("audio-converter", 1.6, 1.6, GlyphWidth, GlyphHeight, GlyphConverter),
        new("spectrum-viewer", 2, 2, GlyphWidth, GlyphHeight, GlyphSpectrum),
        new("lossless-detector", 1.5, 1.5, GlyphWidth, GlyphHeight, GlyphLossless),
        new("loudness-scanner", 1.8, 1.8, GlyphWidth, GlyphHeight, GlyphLoudness),
        new("cue-splitter", 1.6, 1.6, GlyphWidth, GlyphHeight, GlyphCue),
        new("filename-normalizer", 1.6, 1.6, GlyphWidth, GlyphHeight, GlyphNormalizer),
    }.ToDictionary(scene => scene.Id);

    public static IReadOnlyCollection<string> Ids => Demos.Keys;

    public static DoodleScene? Demo(string toolId) => Demos.GetValueOrDefault(toolId);

    public static DoodleScene? Glyph(string toolId) => Glyphs.GetValueOrDefault(toolId);

    /// <summary>Grid paper alone, for surfaces that are paper without a picture.</summary>
    public static DoodleScene Paper { get; } = new("paper", 1, 0, 4, 4, (k, _) => k.Paper());

    /// <summary>A lime name tag in the pixel font, like the website's TOOLS label.</summary>
    public static DoodleScene Label(string text) => new("label", 1, 0, DoodleCanvas.TextWidth(text), 5, (k, _) =>
    {
        k.Dissolve(1, C.Lime, 1);
        k.Text(text, 0, 0, C.Dark);
    });

    // ── Shared art (doodleScenes.js) ────────────────────────────────────────

    private static readonly DoodleSprite Note = DoodleSprite.Parse(
        "...#...", "...##..", "...#.#.", "...#..#", "...#...", "...#...", ".###...", "####...", ".##....");
    private static readonly DoodleSprite Play = DoodleSprite.Parse("#....", "##...", "###..", "####.", "###..", "##...", "#....");
    private static readonly DoodleSprite Cursor = DoodleSprite.Parse(
        "d.......", "dd......", "dwd.....", "dwwd....", "dwwwd...", "dwwwwd..", "dwwwwwd.", "dwwdddd.", "dwd.....", "dd......");

    // Every loop opens and closes with a pixel dissolve.
    private static void Transitions(DoodleCanvas k, double t, double duration)
    {
        k.Dissolve(1 - Seg(t, 0, 0.45));
        k.Dissolve(Seg(t, duration - 0.6, duration - 0.15));
    }

    // The website's album art: a dithered sky, a pixel sun and dark hills.
    private static void SunsetCover(DoodleCanvas k, double x, double y, int size)
    {
        k.Px(x, y, size, size, C.Light);
        k.Dither(x, y, size, size, (dx, dy) => 1.05 - dy / size * 1.3, C.Sky);
        k.Circle(x + size * 0.5, y + size * 0.62, size * 0.22, C.Warm);
        k.Columns(x, y + size, size, i => size * (0.2 + 0.07 * Math.Sin((double)i / size * 11 + 1) + 0.04 * Math.Sin((double)i / size * 29)), C.Screen);
        if (size < 18) return;
        k.Px(x + size * 0.18, y + size * 0.2, 1, 1, C.Light);
        k.Px(x + size * 0.8, y + size * 0.12, 1, 1, C.Light);
    }

    private static void Equalizer(DoodleCanvas k, double x, double baseline, int count, double height, double t, C fill, int width = 2, int gap = 1)
    {
        var q = OnTwelves(t);
        k.Columns(x, baseline, count, i => 1 + (height - 1) * (0.5 + 0.5 * Math.Sin(q * (5 + i * 1.3) + i * 2.1)) * (0.65 + 0.35 * Math.Sin(q * 2.3 + i)), fill, width, gap);
    }

    // A note that drifts up and away, stepping on twelves.
    private static void RisingNote(DoodleCanvas k, double x, double y, double age, C fill)
    {
        if (age < 0 || age > 1.6) return;
        var a = OnTwelves(age) / 1.6;
        k.Sprite(Note, x + Math.Sin(a * 5) * 3 + a * 6, y - a * 20, fill);
    }

    // A card of paper: ink edge, light face, printed off register.
    private static void Card(DoodleCanvas k, double x, double y, int w, int h, C offset = C.Sky)
    {
        k.Offset(x, y, w, h, offset, 3);
        k.Px(x, y, w, h, C.Ink);
        k.Px(x + 1, y + 1, w - 2, h - 2, C.Light);
    }

    // A card with a dark title strip, like a small window.
    private static void Window(DoodleCanvas k, double x, double y, int w, int h, string title, C offset = C.Sky)
    {
        Card(k, x, y, w, h, offset);
        k.Px(x, y, w, 9, C.Ink);
        k.Text(title, x + 4, y + 2, C.Light);
        k.Px(x + w - 6, y + 4, 2, 1, C.Muted);
    }

    // A dark screen panel, the surface sound is drawn on.
    private static void Screen(DoodleCanvas k, double x, double y, int w, int h, C offset = C.Lime)
    {
        k.Offset(x, y, w, h, offset, 3);
        k.Px(x, y, w, h, C.Ink);
        k.Px(x + 1, y + 1, w - 2, h - 2, C.Screen);
    }

    private static void Check(DoodleCanvas k, double x, double y, int id, double progress, C fill = C.Warm, double size = 1) =>
        k.Ink(DoodleShapes.Check(x, y, size), new InkOptions { Id = id, Fill = fill, Width = 0.9, Progress = progress });

    private static void Cross(DoodleCanvas k, double x, double y, int id, double progress, C fill = C.Warm)
    {
        k.Ink(DoodleShapes.Line(x, y, x + 5, y + 5), new InkOptions { Id = id, Fill = fill, Width = 0.9, Progress = Seg(progress, 0, 0.5) });
        k.Ink(DoodleShapes.Line(x + 5, y, x, y + 5), new InkOptions { Id = id + 1, Fill = fill, Width = 0.9, Progress = Seg(progress, 0.5, 1) });
    }

    // A sticker that slaps down at a moment and leaves before the loop's last dissolve.
    private static void Slapped(DoodleCanvas k, double t, double at, double x, double y, string text, C face, double angle, double until = double.MaxValue) =>
        k.Sticker(x, y, text, face, angle, t < until ? Slap(t - at) : 0);

    // Numbers in the pixel font, which has a full stop and a hyphen but no other separators or signs.
    private static string Number(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);

    // ── Demos ───────────────────────────────────────────────────────────────

    private static readonly int[] Beats = [52, 84, 116];

    // Lyrics running early are moved onto the beat in five held steps of 100 ms.
    private static void LrcOffset(DoodleCanvas k, double t)
    {
        const double d = 9;
        k.Paper();
        Screen(k, 12, 8, 136, 26);
        var head = 14 + 132 * Seg(OnTwelves(t), 0.5, d - 0.8);
        for (var i = 0; i < 66; i++)
        {
            var x = 14 + i * 2;
            var near = Beats.Min(beat => Math.Abs(x - beat));
            var amp = Math.Round(2 + 7 * Math.Exp(-near * near / 18.0) + 2 * Math.Abs(Math.Sin(i * 1.7)));
            k.Px(x, 21 - amp, 1, amp * 2, x < head ? C.Lime : C.Muted);
        }
        foreach (var beat in Beats)
        {
            k.Px(beat - 1, 10, 3, 1, C.Warm);
            k.Px(beat, 11, 1, 1, C.Warm);
        }
        k.Px(Math.Round(head), 9, 1, 24, C.Light);

        var steps = (int)Math.Round(Seg(t, 2.9, 3.9) * 5);
        double[] seconds = [12.0, 15.2, 18.6];
        for (var row = 0; row < 3; row++)
        {
            var y = 44 + row * 10;
            var beat = Beats[row];
            k.Ink(DoodleShapes.Line(beat, 36, beat, y + 8), new InkOptions { Id = 10 + row, Width = 0.5, Fill = C.Muted, Dash = [1.6, 1.4], Wobble = 0.15 });
            k.Text("00:" + Number(seconds[row] + steps * 0.1, "00.0"), 14, y + 1, steps == 5 ? C.Ink : C.Muted);
            var x = beat - 10 + steps * 2;
            var aligned = steps == 5;
            k.Pill(x + 1, y + 1, 24, 7, C.Shadow);
            k.Pill(x, y, 24, 7, aligned ? C.Lime : C.Sky);
            k.Px(x + 4, y + 3, 16 - row * 3, 1, C.Dark);
            if (aligned) Check(k, beat + 30, y + 3, 20 + row * 3, Seg(t, 4.1 + row * 0.25, 4.35 + row * 0.25));
        }
        if (t > 1.1 && t < 2.9)
            k.Ink(DoodleShapes.Loop(Beats[0] - 5, 47.5, 9, 6.5), new InkOptions { Id = 30, Fill = C.Warm, Width = 0.8, Progress = Seg(t, 1.15, 1.6) });
        Slapped(k, t, 2.6, 128, 81, "+500MS", C.Warm, -0.08);
        if (t > 2.7) k.Tape(110, 77.5, 8, -0.6, C.Lime);
        if (t > 4.9 && Math.Floor(t * 3) % 2 == 1) k.Sparkle(152, 40, 3, new InkOptions { Id = 34 });
        Transitions(k, t, d);
    }

    private static readonly string[] SheetLines = ["LET MUSIC FLOW", "KEEP EVERY LINE", "CLOSE TO YOU", "HUM ALONG", "STAY A WHILE", "LA LA LA"];
    private static readonly string[] SheetTimes = ["00:12", "00:18", "00:25", "00:09", "00:38", "00:44"];

    // Each line is read in turn; one runs backwards in time, is marked, and is put right.
    private static void LrcValidator(DoodleCanvas k, double t)
    {
        const double d = 9;
        const int bad = 3;
        k.Paper();
        Window(k, 10, 8, 100, 66, "SONG.LRC");
        var fixedAt = 4.9;
        var ok = 0;
        for (var i = 0; i < SheetLines.Length; i++)
        {
            var y = 21 + i * 8;
            var start = 0.8 + i * 0.5;
            var current = t >= start && t < start + 0.5;
            if (current) k.Marker(34, y + 2.5, DoodleCanvas.TextWidth(SheetLines[i]) + 4, Seg(t, start, start + 0.3));
            // The time is swapped while the dissolve covers it.
            var repaired = t >= fixedAt + 0.3;
            k.Text(i == bad && repaired ? "00:31" : SheetTimes[i], 14, y, i == bad && !repaired && t >= start ? C.Warm : C.Muted);
            k.Text(SheetLines[i], 36, y, C.Ink);
            if (t < start + 0.3) continue;
            if (i == bad && t < fixedAt + 0.6)
            {
                Cross(k, 114, y, 40, Seg(t, start + 0.3, start + 0.55));
                if (t > start + 0.5 && t < fixedAt + 0.6)
                    k.Ink(DoodleShapes.Loop(22.5, y + 2.5, 11, 5), new InkOptions { Id = 44, Fill = C.Warm, Width = 0.8, Progress = Seg(t, start + 0.5, start + 0.9) });
                k.Dissolve(Seg(t, fixedAt, fixedAt + 0.3) - Seg(t, fixedAt + 0.3, fixedAt + 0.6), C.Light, 2, (13, y - 1, 20, 7));
                k.Dissolve(Seg(t, fixedAt + 0.2, fixedAt + 0.6), C.Paper, 2, (112, y - 2, 10, 9));
                continue;
            }
            Check(k, 114, y + 2, 50 + i * 3, Seg(t, i == bad ? fixedAt + 0.6 : start + 0.3, (i == bad ? fixedAt + 0.6 : start + 0.3) + 0.25), C.Lime);
            ok++;
        }
        Screen(k, 126, 46, 28, 22, C.Warm);
        var all = ok == SheetLines.Length;
        k.Text($"{ok}/6", 140, 52, all ? C.Lime : t > 3.0 ? C.Warm : C.Light, 2, DoodleCanvas.Align.Center);
        Slapped(k, t, fixedAt + 0.9, 138, 30, "OK!", C.Lime, 0.16);
        if (t > fixedAt + 1) k.Tape(150, 24, 7, 0.7, C.Sky);
        if (all && Math.Floor(t * 3) % 2 == 1) k.Sparkle(124, 40, 3, new InkOptions { Id = 60 });
        Transitions(k, t, d);
    }

    private static readonly string[] SrtTimes = ["00:12 > 00:15", "00:15 > 00:18", "00:18 > 00:22"];
    private static readonly int[] LyricWidths = [28, 22, 30];

    // Lines hop across one by one and are written out in the other format.
    private static void Conversion(DoodleCanvas k, double t, bool toSrt)
    {
        const double d = 8.5;
        k.Paper();
        Window(k, 6, 10, 60, 62, toSrt ? "LRC" : "SRT", C.Sky);
        Window(k, 94, 10, 60, 62, toSrt ? "SRT" : "LRC", C.Lime);
        var link = DoodleShapes.Curve(68, 40, 80, 22, 92, 40);
        k.Arrow(link, new InkOptions { Id = 70, Width = 0.8, Dash = [2.2, 1.6], Progress = EaseOut(Seg(t, 0.6, 1.2)) });
        for (var i = 0; i < 3; i++)
        {
            var leave = 1.3 + i * 1.5;
            var arrive = leave + 0.6;
            if (t >= leave && t < leave + 0.6) k.Marker(9, (toSrt ? 24 + i * 9 : 22 + i * 16) + 2.5, toSrt ? 54 : 52, Seg(t, leave, leave + 0.25));
            if (toSrt) LrcLine(k, 10, 24 + i * 9, i, int.MaxValue);
            else SrtBlock(k, 10, 22 + i * 16, i, int.MaxValue);
            var hop = Seg(OnTwelves(t), leave, arrive);
            if (hop > 0 && hop < 1)
            {
                var at = (int)Math.Floor(hop * (link.Length - 1));
                var (px, py) = link[at];
                var lift = Math.Abs(Math.Sin(hop * Math.PI * 2)) * 3;
                k.Px(px - 4, py - 3 - lift, 9, 7, C.Ink);
                k.Px(px - 3, py - 2 - lift, 7, 5, toSrt ? C.Lime : C.Sky);
            }
            var typed = (int)Math.Floor((t - arrive) * 24);
            if (typed <= 0) continue;
            if (toSrt) SrtBlock(k, 98, 22 + i * 16, i, typed);
            else LrcLine(k, 98, 24 + i * 9, i, typed);
        }
        // Done: ticked on the new file's title strip.
        Check(k, 139, 15, 80, Seg(t, 5.9, 6.15));
        Slapped(k, t, 0.9, 80, 81, toSrt ? "LRC→SRT" : "SRT→LRC", toSrt ? C.Lime : C.Sky, -0.06);
        if (t > 1.0) k.Tape(62, 77, 8, -0.6, C.Warm);
        if (t > 6) for (var n = 0; n < 2; n++) RisingNote(k, 120, 66, t - 6 - n * 0.7, n % 2 == 1 ? C.Sky : C.Warm);
        Transitions(k, t, d);
    }

    private static void LrcLine(DoodleCanvas k, double x, double y, int index, int typed)
    {
        var stamp = SrtTimes[index][..5];
        k.Text(stamp, x, y, C.Muted, count: typed);
        var bar = Math.Min(LyricWidths[index], (typed - stamp.Length) * 3);
        if (bar > 0) k.Px(x + 21, y + 2, bar, 1, C.Ink);
    }

    private static void SrtBlock(DoodleCanvas k, double x, double y, int index, int typed)
    {
        k.Text($"{index + 1}", x, y, C.Warm, count: typed);
        k.Text(SrtTimes[index], x + 6, y, C.Muted, count: typed - 1);
        var bar = Math.Min(LyricWidths[index], (typed - 1 - SrtTimes[index].Length) * 3);
        if (bar > 0) k.Px(x + 6, y + 8, bar, 1, C.Ink);
    }

    private static readonly (string Label, string Value)[] Tags = [("TITLE", "CLOSE TO YOU"), ("ARTIST", "LUNA"), ("ALBUM", "SUNSET"), ("YEAR", "2026")];

    // The cover is read first, then its tags are written out beside it.
    private static void Metadata(DoodleCanvas k, double t)
    {
        const double d = 9;
        k.Paper();
        var lift = t > 0.5 && t < 0.75 ? 1 : 0;
        k.Offset(14, 14 - lift, 40, 40, C.Warm, 3);
        k.Px(13, 13 - lift, 42, 42, C.Ink);
        SunsetCover(k, 14, 14 - lift, 40);
        if (t > 0.9 && t < 2.2)
        {
            var scan = 14 + Math.Round(Seg(OnTwelves(t), 0.9, 2.0) * 39);
            k.Px(14, scan, 40, 1, C.Lime);
        }
        var start = 1.6;
        for (var i = 0; i < Tags.Length; i++)
        {
            var y = 16 + i * 9;
            var at = start + i * 0.55;
            if (t < at) continue;
            var typed = (int)Math.Floor((t - at) * 30);
            if (i == 0 && t > 4.2) k.Marker(90, y + 2.5, DoodleCanvas.TextWidth(Tags[i].Value) + 4, Seg(t, 4.2, 4.5));
            k.Text(Tags[i].Label, 64, y, C.Muted, count: typed);
            k.Text(Tags[i].Value, 92, y, C.Ink, count: typed - Tags[i].Label.Length);
        }
        var pills = new[] { "FLAC", "24/96", "4:12" };
        var cursor = 64.0;
        for (var i = 0; i < pills.Length; i++)
        {
            var w = DoodleCanvas.TextWidth(pills[i]) + 8;
            var scale = Slap(t - 3.9 - i * 0.2);
            if (scale > 0)
            {
                var bump = scale > 1 ? -1 : 0;
                k.Pill(cursor + 1, 54 + bump + 1, w, 9, C.Shadow);
                k.Pill(cursor, 54 + bump, w, 9, C.Ink);
                if (i > 0) k.Pill(cursor + 1, 55 + bump, w - 2, 7, C.Light);
                k.Text(pills[i], cursor + 4, 56 + bump, i == 0 ? C.Paper : C.Ink);
            }
            cursor += w + 4;
        }
        Slapped(k, t, 0.6, 30, 64, "TAGS", C.Lime, -0.14);
        if (t > 0.7) k.Tape(46, 60, 7, 0.6, C.Sky);
        for (var n = 0; n < 3; n++) RisingNote(k, 44, 18, t - 5.2 - n * 0.8, n % 2 == 1 ? C.Sky : C.Warm);
        Transitions(k, t, d);
    }

    private static readonly string[] MessyNames = ["01_TRACK_FINAL2", "NEW SONG COPY", "AUDIO_0042"];
    private static readonly string[] TidyNames = ["LUNA - SONG A", "LUNA - SONG B", "LUNA - SONG C"];
    private static readonly DoodleSprite FileIcon = DoodleSprite.Parse(
        "#####..", "#sss##.", "#sss#s#", "#sssss#", "#sssss#", "#sssss#", "#sssss#", "#######");

    // A template, an explicit Apply, and messy names written out tidily one by one.
    private static void Normalizer(DoodleCanvas k, double t)
    {
        const double d = 9;
        k.Paper();
        Slapped(k, t, 0.5, 80, 13, "ARTIST - TITLE", C.Lime, -0.04);
        if (t > 0.6) k.Tape(51, 9, 8, -0.7, C.Sky);
        const double apply = 2.0;
        for (var i = 0; i < 3; i++)
        {
            var y = 30 + i * 13;
            var shown = Seg(t, 0.7 + i * 0.15, 0.8 + i * 0.15);
            if (shown <= 0) continue;
            k.Sprite(FileIcon, 18, y - 1);
            var at = apply + 0.4 + i * 0.75;
            if (t < at + 0.25)
            {
                k.Text(MessyNames[i], 30, y, C.Muted);
                k.Ink(DoodleShapes.Squiggle(30, y + 7, DoodleCanvas.TextWidth(MessyNames[i]), 0.8, 5), new InkOptions { Id = 100 + i, Fill = C.Warm, Width = 0.5 });
                k.Dissolve(Seg(t, at, at + 0.25), C.Paper, 2, (29, y - 1, 62, 10));
            }
            else
            {
                var typed = (int)Math.Floor((t - at - 0.25) * 28);
                k.Text(TidyNames[i], 30, y, C.Ink, count: typed);
                if (typed > TidyNames[i].Length) Check(k, 92, y + 2, 110 + i * 3, Seg(t, at + 0.8, at + 1.05));
            }
        }
        // The Apply button, pressed by the cursor.
        var pressed = t > apply - 0.1 && t < apply + 0.15 ? 1 : 0;
        k.Pill(116 + 2, 34 + 2, 34, 11, C.Warm);
        k.Pill(116 + pressed, 34 + pressed, 34, 11, C.Dark);
        k.Text("APPLY", 133 + pressed, 37 + pressed, C.Paper, align: DoodleCanvas.Align.Center);
        if (t > 0.9 && t < apply + 0.7)
        {
            var move = EaseOut(Seg(OnTwelves(t), 1.0, apply - 0.15));
            k.Sprite(Cursor, 146 + (136 - 146) * move, 70 + (40 - 70) * move + pressed);
        }
        Slapped(k, t, 5.3, 128, 70, "TIDY", C.Sky, 0.12);
        if (t > 5.4) k.Tape(140, 64, 7, 0.6, C.Warm);
        if (t > 5.6 && Math.Floor(t * 3) % 2 == 1) k.Sparkle(108, 60, 3, new InkOptions { Id = 120 });
        Transitions(k, t, d);
    }

    // Level of a spectrum column, 0…1, low frequencies loudest; channel shifts the shape a little.
    private static double Band(int i, int count, double q, int channel) =>
        Clamp01((1 - Math.Pow((double)i / count, 0.8) * 0.85) * (0.78 + 0.14 * Math.Sin(q * (3.1 + channel) + i * 0.9 + channel * 1.7) + 0.08 * Math.Sin(q * 7 + i * 2.3)));

    // Two channels drawn side by side, column after column, breathing with the music.
    private static void Spectrum(DoodleCanvas k, double t)
    {
        const double d = 8;
        k.Paper();
        Screen(k, 12, 8, 136, 60);
        var q = OnTwelves(t);
        var built = (int)Math.Floor(Seg(t, 0.6, 1.8) * 44);
        for (var i = 0; i < built; i++)
        {
            var x = 15 + i * 3;
            var left = Math.Round(Band(i, 44, q, 0) * 50);
            var right = Math.Round(Band(i, 44, q, 1) * 50);
            k.Px(x, 66 - left, 1, left, C.Sky);
            k.Px(x + 1, 66 - right, 1, right, C.Warm);
        }
        k.Text("L", 16, 11, C.Sky);
        k.Text("R", 22, 11, C.Warm);
        k.Text("20", 14, 71, C.Muted);
        k.Text("1K", 56, 71, C.Muted);
        k.Text("10K", 100, 71, C.Muted);
        k.Text("20K", 146, 71, C.Muted, align: DoodleCanvas.Align.Right);
        if (t > 2.2)
        {
            var envelope = Enumerable.Range(0, 12).Select(n => (15 + n * 12.0, 66 - Band(n * 4, 44, q, 0) * 50 - 3)).ToArray();
            k.Ink(envelope, new InkOptions { Id = 130, Fill = C.Lime, Width = 0.6, Progress = Seg(t, 2.2, 3.0) });
        }
        Slapped(k, t, 1.2, 140, 8, "L/R", C.Sky, 0.12);
        if (t > 1.3) k.Tape(130, 4, 7, -0.6, C.Lime);
        k.Ink(DoodleShapes.Curve(40, 84, 30, 80, 26, 74), new InkOptions { Id = 132, Width = 0.7, Progress = Seg(t, 3.2, 3.6) });
        if (t > 3.6) k.Text("BASS", 44, 81, C.Ink, count: (int)Math.Floor((t - 3.6) * 16));
        Transitions(k, t, d);
    }

    // A sweep finds where the content stops; the cutoff is marked as a clue, not a verdict.
    private static void Lossless(DoodleCanvas k, double t)
    {
        const double d = 9;
        const int cutoff = 104;
        k.Paper();
        Screen(k, 12, 8, 136, 60, C.Sky);
        var q = OnTwelves(t);
        var sweep = 14 + Math.Round(Seg(q, 0.8, 3.0) * 132);
        for (var i = 0; i < 44; i++)
        {
            var x = 15 + i * 3;
            if (x > sweep) break;
            var h = x < cutoff ? Math.Round(Band(i, 44, q, 0) * 50) : (Math.Floor(q * 6 + i) % 3 == 0 ? 1 : 0);
            if (h > 0) k.Px(x, 66 - h, 2, h, x < cutoff ? C.Sky : C.Muted);
        }
        if (t > 0.8 && t < 3.1) k.Px(sweep, 9, 1, 58, C.Light);
        if (t > 3.1)
        {
            k.Ink(DoodleShapes.Line(cutoff - 1, 10, cutoff - 1, 66), new InkOptions { Id = 140, Fill = C.Warm, Width = 0.6, Dash = [2, 1.5], Progress = Seg(t, 3.1, 3.6), Wobble = 0.15 });
            if (t > 3.6) k.Text("16K", cutoff - 2, 12, C.Warm, align: DoodleCanvas.Align.Right);
        }
        if (t > 4.0) k.Ink(DoodleShapes.Loop(125, 52, 20, 13), new InkOptions { Id = 142, Fill = C.Warm, Width = 0.8, Progress = Seg(t, 4.0, 4.5) });
        k.Text("0", 14, 71, C.Muted);
        k.Text("8K", 56, 71, C.Muted);
        k.Text("16K", cutoff - 1, 71, C.Muted, align: DoodleCanvas.Align.Center);
        k.Text("22K", 146, 71, C.Muted, align: DoodleCanvas.Align.Right);
        Slapped(k, t, 4.4, 138, 8, "16K?", C.Warm, -0.12);
        if (t > 4.5) k.Tape(152, 4, 7, 0.6, C.Lime);
        k.Arrow(DoodleShapes.Curve(110, 82, 118, 82, 120, 70), new InkOptions { Id = 144, Width = 0.7, Head = 2, Progress = Seg(t, 4.9, 5.3) });
        if (t > 5.3) k.Text("CLUE", 107, 80, C.Ink, align: DoodleCanvas.Align.Right, count: (int)Math.Floor((t - 5.3) * 16));
        Transitions(k, t, d);
    }

    // Two meters fill toward their targets while the reading counts up and settles.
    private static void Loudness(DoodleCanvas k, double t)
    {
        const double d = 9;
        k.Paper();
        (string Label, double Y, int Target, int Lit)[] meters = [("INT", 18, 20, 21), ("PEAK", 34, 24, 23)];
        foreach (var (label, y, target, lit) in meters)
        {
            k.Text(label, 8, y + 1, C.Ink);
            var shown = (int)Math.Round(Seg(OnTwelves(t), 0.8, 3.2) * lit);
            var flicker = shown == lit && Math.Floor(t * 6) % 3 == 0 ? -1 : 0;
            for (var s = 0; s < 26; s++)
            {
                var x = 32 + s * 4;
                var on = s < shown + flicker;
                k.Px(x, y, 3, 7, on ? s >= target ? C.Warm : C.Lime : C.Muted);
            }
            var tx = 32 + target * 4 - 1;
            k.Ink(DoodleShapes.Line(tx, y - 3, tx, y + 10), new InkOptions { Id = 150 + (int)y, Width = 0.6, Dash = [1.5, 1.2], Progress = Seg(t, 0.4, 0.8), Wobble = 0.12 });
        }
        Screen(k, 32, 52, 96, 26, C.Sky);
        var reading = -40 + 25.8 * EaseOut(Seg(OnTwelves(t), 0.8, 3.4));
        k.Text(Number(reading, "0.0"), 62, 56, C.Light, 2);
        k.Text("LUFS", 100, 61, C.Lime);
        k.Text("PEAK " + Number(-1.0 - 5 * (1 - Seg(t, 0.8, 3.4)), "0.0") + " DBTP", 80, 70, C.Muted, align: DoodleCanvas.Align.Center);
        if (t > 3.6) Check(k, 140, 36, 160, Seg(t, 3.6, 3.85));
        Slapped(k, t, 0.5, 144, 14, "LUFS", C.Warm, 0.14);
        if (t > 0.6) k.Tape(132, 9, 7, -0.6, C.Sky);
        if (t > 3.9 && Math.Floor(t * 3) % 2 == 1) k.Sparkle(140, 58, 3, new InkOptions { Id = 162 });
        Transitions(k, t, d);
    }

    // The album is cut at its CUE marks and drops into three tracks.
    private static void CueSplitter(DoodleCanvas k, double t)
    {
        const double d = 9;
        k.Paper();
        k.Offset(12, 12, 136, 16, C.Lime, 3);
        k.Px(12, 12, 136, 16, C.Ink);
        k.Px(13, 13, 134, 14, C.Light);
        SunsetCover(k, 14, 14, 12);
        for (var i = 0; i < 58; i++)
        {
            var h = (int)Math.Round(2 + 3 * Math.Abs(Math.Sin(i * 0.7)) + 2 * Math.Abs(Math.Sin(i * 0.23)));
            k.Px(29 + i * 2, 20 - h / 2.0, 1, h, C.Muted);
        }
        int[] cuts = [66, 108];
        (int X, int W, C Fill)[] tracks = [(28, 36, C.Lime), (68, 38, C.Sky), (110, 36, C.Warm)];
        for (var c = 0; c < cuts.Length; c++)
        {
            k.Ink(DoodleShapes.Line(cuts[c], 6, cuts[c], 34), new InkOptions { Id = 170 + c, Fill = C.Warm, Width = 0.7, Dash = [2, 1.4], Progress = Seg(t, 0.9 + c * 0.35, 1.3 + c * 0.35), Wobble = 0.15 });
            if (t > 1.3 + c * 0.35 && t < 1.6 + c * 0.35) k.Sparkle(cuts[c], 6, 3, new InkOptions { Id = 176 + c * 5 });
        }
        for (var i = 0; i < tracks.Length; i++)
        {
            var (x, w, fill) = tracks[i];
            var at = 2.0 + i * 0.4;
            if (t < at) continue;
            var fall = EaseOut(Seg(OnTwelves(t), at, at + 0.35));
            var y = 30 + 16 * fall;
            k.Offset(x, y, w, 14, C.Shadow, 2);
            k.Px(x, y, w, 14, C.Ink);
            k.Px(x + 1, y + 1, w - 2, 12, fill);
            k.Text($"0{i + 1}", x + 4, y + 5, C.Dark);
            k.Columns(x + 16, y + 11, 6, n => 2 + 3 * Math.Abs(Math.Sin(n * 1.3 + i)), C.Dark, 1, 1);
            if (fall >= 1) k.Text($"0{i + 1}.FLAC", x + w / 2.0, 64, C.Muted, align: DoodleCanvas.Align.Center, count: (int)Math.Floor((t - at - 0.4) * 20));
        }
        if (t > 3.8) for (var i = 0; i < 3; i++) Check(k, tracks[i].X + tracks[i].W / 2.0 - 3, 75, 190 + i * 3, Seg(t, 3.8 + i * 0.2, 4.05 + i * 0.2));
        Slapped(k, t, 0.6, 14, 42, "CUE", C.Sky, -0.14);
        if (t > 0.7) k.Tape(20, 36, 6, 0.7, C.Warm);
        Transitions(k, t, d);
    }

    // A FLAC file passes its music, note by note, into a new MP3 that prints in pixel by pixel.
    private static void Converter(DoodleCanvas k, double t)
    {
        const double d = 9;
        k.Paper();
        AudioFile(k, 16, 16, "FLAC", C.Sky, 1);
        var made = Seg(t, 1.6, 4.4);
        AudioFile(k, 112, 16, "MP3", C.Lime, made);
        var link = DoodleShapes.Line(52, 36, 106, 36);
        k.Arrow(link, new InkOptions { Id = 200, Width = 0.8, Dash = [2.2, 1.6], Progress = EaseOut(Seg(t, 0.8, 1.4)) });
        for (var n = 0; n < 4; n++)
        {
            var hop = Seg(OnTwelves(t), 1.5 + n * 0.7, 2.3 + n * 0.7);
            if (hop <= 0 || hop >= 1) continue;
            var x = 52 + 50 * hop;
            k.Sprite(Note, x - 3, 27 - Math.Abs(Math.Sin(hop * Math.PI * 2)) * 3, n % 2 == 1 ? C.Warm : C.Ink);
        }
        k.Pill(58, 50, 44, 7, C.Ink);
        k.Pill(59, 51, 42, 5, C.Light);
        var bar = (int)Math.Round(made * 40);
        if (bar > 0) k.Px(60, 52, bar, 3, C.Warm);
        k.Text($"{(int)Math.Round(made * 100)}%", 80, 60, C.Muted, align: DoodleCanvas.Align.Center);
        Slapped(k, t, 4.6, 128, 72, "192K", C.Warm, -0.1);
        if (t > 4.7) k.Tape(114, 68, 7, -0.6, C.Sky);
        if (t > 4.7 && Math.Floor(t * 3) % 2 == 1) k.Sparkle(150, 14, 3, new InkOptions { Id = 210 });
        if (t > 4.8) for (var n = 0; n < 3; n++) RisingNote(k, 124, 18, t - 4.8 - n * 0.8, n % 2 == 1 ? C.Sky : C.Warm);
        Transitions(k, t, d);
    }

    // An audio file card; the face prints in dithered pixel by pixel as made goes from 0 to 1.
    private static void AudioFile(DoodleCanvas k, double x, double y, string label, C face, double made)
    {
        const int w = 32, h = 42;
        if (made <= 0)
        {
            k.Ink(DoodleShapes.Box(x, y, w, h), new InkOptions { Id = 220, Fill = C.Muted, Width = 0.6, Dash = [1.6, 1.4] });
            return;
        }
        k.Offset(x, y, w, h, C.Shadow, 3);
        k.Px(x, y, w, h, C.Ink);
        k.Px(x + 1, y + 1, w - 2, h - 2, C.Light);
        k.Dither(x + 1, y + 1, w - 2, h - 12, (dx, dy) => made * 1.6 - dy / (h - 12.0) * 0.6, face);
        if (made >= 1)
        {
            k.Sprite(Note, x + w / 2.0 - 4, y + 8, C.Dark, 1);
            k.Sprite(Note, x + w / 2.0 - 1, y + 10, C.Dark, 1);
        }
        k.Px(x + 1, y + h - 11, w - 2, 10, C.Dark);
        k.Text(label, x + w / 2.0, y + h - 8, C.Paper, align: DoodleCanvas.Align.Center, count: made >= 1 ? int.MaxValue : (int)(made * label.Length));
    }

    // ── Glyphs ──────────────────────────────────────────────────────────────
    // Each draws the website's still (src/tools/pixelGlyphs.js) at its poster time, on its own paper,
    // and lifts one cell while it moves, the way the website's card picture does on hover.

    private static readonly DoodleSprite ChevronDown = DoodleSprite.Parse("o...o", ".o.o.", "..o..");

    private static void GlyphBegin(DoodleCanvas k, double t, double duration)
    {
        k.Paper();
        k.Shift = (0, t < duration ? -1 : 0);
    }

    private static int Bob(double t, double duration) => t < duration && Math.Floor(t * 5) % 2 == 1 ? 1 : 0;

    private static void GlyphOffset(DoodleCanvas k, double t)
    {
        GlyphBegin(k, t, 1.6);
        k.Text("00:12", 4, 0, C.Muted);
        k.Sprite(ChevronDown, 17, 6 + Bob(t, 1.2));
        k.Text("00:1", 4, 10, C.Ink);
        k.Text(t < 0.4 ? "2" : t < 0.8 ? "3" : "4", 18, 10, C.Warm);
    }

    private static readonly DoodleSprite GlyphCheck = DoodleSprite.Parse("....l", "l..l.", ".ll..");
    private static readonly DoodleSprite GlyphCross = DoodleSprite.Parse("o..o", ".oo.", ".oo.", "o..o");

    private static void GlyphValidator(DoodleCanvas k, double t)
    {
        GlyphBegin(k, t, 1.8);
        (int Y, int Length)[] lines = [(1, 11), (6, 8), (11, 12)];
        for (var i = 0; i < lines.Length; i++)
        {
            var (y, length) = lines[i];
            var at = i * 0.35;
            var shown = t >= 1.8 ? length : (int)Math.Round(Seg(t, at, at + 0.3) * length);
            k.Px(1, y, 3, 2, C.Sky);
            if (shown > 0) k.Px(5, y, shown, 2, C.Ink);
            if (t < 1.8 && t < at + 0.3) continue;
            if (i == 1) k.Sprite(GlyphCross, 19, 5);
            else k.Sprite(GlyphCheck, 19, y - 1);
        }
    }

    private static void GlyphConvert(DoodleCanvas k, double t, string from, string to)
    {
        GlyphBegin(k, t, 1.6);
        k.Text(from, 7, 0, C.Muted);
        k.Sprite(ChevronDown, 10, 6 + Bob(t, 0.8));
        k.Text(to, 7, 10, C.Ink, count: t >= 1.6 ? 3 : (int)Math.Floor(Seg(t, 0.3, 1.2) * 3.99));
    }

    private static readonly DoodleSprite GlyphCover = DoodleSprite.Parse(
        "###########", "#sssssssss#", "#ssssossss#", "#sssooosss#", "#ssoooooss#", "#sssooosss#",
        "#sssssssss#", "#lllllllll#", "#lllllllll#", "#lllllllll#", "###########");

    private static void GlyphMetadata(DoodleCanvas k, double t)
    {
        GlyphBegin(k, t, 1.6);
        k.Sprite(GlyphCover, 1, 2);
        (int Y, int Length, C Fill, int Height)[] tags = [(3, 10, C.Ink, 2), (7, 7, C.Muted, 1), (9, 9, C.Muted, 1), (11, 5, C.Muted, 1)];
        for (var i = 0; i < tags.Length; i++)
        {
            var (y, length, fill, height) = tags[i];
            var shown = t >= 1.6 ? length : (int)Math.Round(Seg(t, 0.15 + i * 0.25, 0.4 + i * 0.25) * length);
            if (shown > 0) k.Px(14, y, shown, height, fill);
        }
    }

    private static readonly DoodleSprite GlyphFlac = DoodleSprite.Parse(
        "########", "#ssssss#", "#sss#ss#", "#ss###s#", "#s####s#", "#ss###s#", "#sss#ss#", "#ssssss#", "########");
    private static readonly DoodleSprite GlyphMp3 = DoodleSprite.Parse(
        "########", "#llllll#", "#ll#lll#", "#l###ll#", "#l####l#", "#l###ll#", "#ll#lll#", "#llllll#", "########");
    private static readonly DoodleSprite ArrowRight = DoodleSprite.Parse("..o..", "...o.", "ooooo", "...o.", "..o..");

    private static void GlyphConverter(DoodleCanvas k, double t)
    {
        GlyphBegin(k, t, 1.6);
        k.Sprite(GlyphFlac, 1, 3);
        var step = t >= 1.6 ? 0 : (int)Math.Floor(t * 6) % 3 - 1;
        k.Sprite(ArrowRight, 10 + step, 5);
        if (t >= 1.1)
        {
            k.Sprite(GlyphMp3, 16, 3);
            return;
        }
        // The new file fills in from the bottom, a row at a time.
        k.Frame(16, 3, 8, 9, C.Ink);
        var rows = (int)Math.Floor(Seg(t, 0.2, 1.1) * 7);
        if (rows > 0) k.Px(17, 11 - rows, 6, rows, C.Lime);
    }

    private static readonly int[] SpectrumCaps = [9, 6, 3, 1, 2, 4, 3, 5, 7, 8, 10, 11];

    private static void GlyphSpectrum(DoodleCanvas k, double t)
    {
        GlyphBegin(k, t, 2);
        var q = OnTwelves(t);
        for (var i = 0; i < SpectrumCaps.Length; i++)
        {
            var x = 1 + i * 2;
            var swing = t >= 2 ? 0 : (int)Math.Round(2 * Math.Sin(q * 9 + i * 1.3) * Math.Sin(q * Math.PI / 2));
            var cap = Math.Clamp(SpectrumCaps[i] + swing, 0, 12);
            k.Px(x, cap, 1, 1, i == 3 ? C.Warm : C.Sky);
            k.Px(x, cap + 1, 1, 13 - cap, C.Ink);
        }
        k.Px(0, 14, 25, 1, C.Ink);
    }

    private static readonly int[] LosslessCaps = [2, 4, 2, 5, 4, 6, 7, 8];

    private static void GlyphLossless(DoodleCanvas k, double t)
    {
        GlyphBegin(k, t, 1.5);
        var q = OnTwelves(t);
        for (var i = 0; i < LosslessCaps.Length; i++)
        {
            var x = 1 + i * 2;
            var swing = t >= 1.5 ? 0 : (int)Math.Round(Math.Sin(q * 10 + i * 1.7));
            var cap = Math.Clamp(LosslessCaps[i] + swing, 0, 12);
            k.Px(x, cap, 1, 1, C.Sky);
            k.Px(x, cap + 1, 1, 13 - cap, C.Ink);
        }
        // The cutoff line marches down while it moves: two dashes on, one off.
        var march = t >= 1.5 ? 0 : (int)Math.Floor(t * 6) % 3;
        for (var y = 0; y < 14; y++)
            if ((y - march + 3) % 3 != 2) k.Px(17, y, 1, 1, C.Warm);
        k.Px(19, 11, 1, 3, C.Muted);
        k.Px(21, 12, 1, 2, C.Muted);
        k.Px(23, 13, 1, 1, C.Muted);
        k.Px(0, 14, 25, 1, C.Ink);
    }

    private static void GlyphLoudness(DoodleCanvas k, double t)
    {
        GlyphBegin(k, t, 1.8);
        foreach (var y in new[] { 1, 2, 6, 7, 8, 12, 13 }) k.Px(16, y, 1, 1, C.Ink);
        (int Y, C[] Lit)[] meters = [(3, [C.Lime, C.Lime, C.Lime, C.Lime, C.Warm, C.Muted]), (9, [C.Lime, C.Lime, C.Lime, C.Muted, C.Muted, C.Muted])];
        for (var m = 0; m < meters.Length; m++)
        {
            var (y, lit) = meters[m];
            var shown = t >= 1.8 ? 6 : (int)Math.Floor(Seg(t, 0.1 + m * 0.15, 1.2 + m * 0.15) * 6.99);
            for (var s = 0; s < 6; s++)
                k.Px(1 + s * 4, y, 3, 3, s < shown ? lit[s] : C.Muted);
        }
    }

    private static readonly DoodleSprite GlyphAlbum = DoodleSprite.Parse(
        "#######################", "#wwwwwwowwwwwwwowwwwww#", "#w#w##www#w###www#w##w#", "#wwwwwwowwwwwwwowwwwww#", "#######################");

    private static void GlyphCue(DoodleCanvas k, double t)
    {
        GlyphBegin(k, t, 1.6);
        var blink = t < 1.6 && Math.Floor(t * 6) % 2 == 1;
        foreach (var y in new[] { 0, 6, 8 })
            if (!blink) { k.Px(8, y, 1, 1, C.Warm); k.Px(16, y, 1, 1, C.Warm); }
        k.Sprite(GlyphAlbum, 1, 1);
        C[] fills = [C.Lime, C.Sky, C.Warm];
        for (var i = 0; i < 3; i++)
        {
            var drop = t >= 1.6 ? 0 : (int)Math.Round((1 - Seg(OnTwelves(t), 0.2 + i * 0.2, 0.5 + i * 0.2)) * 3);
            var x = 1 + i * 8;
            var y = 10 - drop;
            if (drop >= 3) continue;
            k.Frame(x, y, 7, 4, C.Ink);
            k.Px(x + 1, y + 1, 5, 2, fills[i]);
        }
    }

    private static readonly DoodleSprite GlyphMessy = DoodleSprite.Parse(
        "....m............m.......", ".mm.m.mmmm.m.mmm.m.mmmm..", ".mm.m.mmmm.m.mmm.m.mmmm..", "...........m.............");

    private static void GlyphNormalizer(DoodleCanvas k, double t)
    {
        GlyphBegin(k, t, 1.6);
        var jitter = t < 0.6 && Math.Floor(t * 8) % 2 == 1 ? 1 : 0;
        k.Sprite(GlyphMessy, jitter, 0);
        k.Sprite(ChevronDown, 10, 6 + Bob(t, 0.9));
        var shown = t >= 1.6 ? 25 : (int)Math.Round(Seg(t, 0.5, 1.3) * 24);
        k.Px(1, 11, 3, 2, C.Sky);
        if (shown > 5) k.Px(5, 11, Math.Min(12, shown - 5), 2, C.Ink);
        if (shown > 18) k.Px(18, 11, 1, 2, C.Ink);
        if (shown > 20) k.Px(20, 11, Math.Min(4, shown - 20), 2, C.Lime);
    }
}
