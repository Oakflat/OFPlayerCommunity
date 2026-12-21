using System.Globalization;
using System.Text;

namespace OFPlayer.WinUI.Core.MusicTools;

public enum MusicToolCategory { Lyrics, Audio, Library }

public enum MusicToolInput { Lyrics, Subtitles, Cue, Audio }

/// <summary>What the tools page needs to know about a tool before the worker is involved.</summary>
public sealed record MusicToolInfo(string Id, MusicToolCategory Category, MusicToolInput Input, bool MultipleFiles,
    bool NeedsOutputFolder, bool PreviewsFirst, string[] Keywords)
{
    private static readonly string[] AudioExtensions = [".flac", ".wav", ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".aiff", ".aif", ".alac", ".wma"];

    public bool AcceptsText => Input is MusicToolInput.Lyrics or MusicToolInput.Subtitles;

    public string[] Extensions => Input switch
    {
        MusicToolInput.Lyrics => [".lrc", ".txt"],
        MusicToolInput.Subtitles => [".srt", ".txt"],
        MusicToolInput.Cue => [".cue"],
        _ => AudioExtensions,
    };

    public bool Accepts(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// The tools in the order and grouping of ofplayer.org/tools, with the website's search: every word
/// must fit somewhere, names count most, and a Chinese phrase also fits when most of its pairs appear.
/// </summary>
public static class MusicToolsCatalog
{
    public const double CardMinimumWidth = 232;
    public const double CardGap = 16;

    public static IReadOnlyList<MusicToolInfo> All { get; } =
    [
        new("lrc-offset", MusicToolCategory.Lyrics, MusicToolInput.Lyrics, false, false, false,
            ["lrc offset", "fix lyrics sync", "lrc timestamp", "lyrics not synced", "lyrics out of sync", "歌词偏移", "歌词不同步", "歌词对不上"]),
        new("lrc-validator", MusicToolCategory.Lyrics, MusicToolInput.Lyrics, false, false, false,
            ["lrc validator", "lrc format check", "lrc error", "lrc timestamp error", "lyrics not showing", "歌词格式检查", "歌词不显示"]),
        new("lrc-to-srt", MusicToolCategory.Lyrics, MusicToolInput.Lyrics, false, false, false,
            ["lrc to srt", "lyrics to subtitle", "lrc srt converter", "歌词转字幕"]),
        new("srt-to-lrc", MusicToolCategory.Lyrics, MusicToolInput.Subtitles, false, false, false,
            ["srt to lrc", "subtitle to lyrics", "srt lrc converter", "字幕转歌词"]),
        new("audio-metadata-viewer", MusicToolCategory.Audio, MusicToolInput.Audio, false, false, false,
            ["audio metadata", "mp3 metadata", "flac metadata", "id3 tag", "cover art", "音频元数据", "标签查看", "封面"]),
        new("audio-converter", MusicToolCategory.Audio, MusicToolInput.Audio, true, true, false,
            ["audio converter", "flac to mp3", "mp3 to flac", "wav to mp3", "audio format convert", "音频格式转换", "转mp3", "转flac"]),
        new("spectrum-viewer", MusicToolCategory.Audio, MusicToolInput.Audio, false, false, false,
            ["spectrum", "frequency spectrum", "spectrum analyzer", "high frequency rolloff", "音频频谱", "频谱分析", "高频截断"]),
        new("lossless-detector", MusicToolCategory.Audio, MusicToolInput.Audio, false, false, false,
            ["lossless detector", "fake flac", "pseudo lossless", "lossy to lossless", "真假无损", "假无损检测", "音频质量检测"]),
        new("loudness-scanner", MusicToolCategory.Audio, MusicToolInput.Audio, false, false, false,
            ["loudness", "lufs", "replaygain", "true peak", "dynamic range", "响度扫描", "音量均衡", "音量"]),
        new("cue-splitter", MusicToolCategory.Audio, MusicToolInput.Cue, false, true, true,
            ["cue splitter", "cue sheet", "split flac", "split wav", "album splitter", "cue切轨", "整轨专辑切割", "分轨"]),
        new("filename-normalizer", MusicToolCategory.Library, MusicToolInput.Audio, true, false, true,
            ["rename music files", "filename", "music file organizer", "音乐文件重命名", "文件名规范", "整理文件名"]),
    ];

    public static IReadOnlyList<MusicToolCategory> Categories { get; } = [MusicToolCategory.Lyrics, MusicToolCategory.Audio, MusicToolCategory.Library];

    public static MusicToolInfo Get(string id) =>
        All.FirstOrDefault(tool => tool.Id == id) ?? throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown music tool.");

    public static string CategoryId(MusicToolCategory category) => category.ToString().ToLowerInvariant();

    /// <summary>The dropped files a tool can take: those of its types, and only the first for a single-file tool.</summary>
    public static (string[] Accepted, int Rejected) TakeDropped(MusicToolInfo tool, IEnumerable<string> paths)
    {
        var all = paths.ToArray();
        var accepted = all.Where(tool.Accepts).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!tool.MultipleFiles && accepted.Length > 1) accepted = [accepted[0]];
        return (accepted, all.Length - accepted.Length);
    }

    /// <summary>How many cards fit across: one to four, never narrower than the card's minimum.</summary>
    public static int GalleryColumns(double width) =>
        !double.IsFinite(width) || width <= 0 ? 1 : Math.Clamp((int)Math.Floor((width + CardGap) / (CardMinimumWidth + CardGap)), 1, 4);

    /// <summary>
    /// The tools matching every word of the query, best first; an empty query keeps the order.
    /// text gives a tool's shown name, its category's name and its description in the current language.
    /// </summary>
    public static IReadOnlyList<MusicToolInfo> Search(string query, Func<MusicToolInfo, (string Name, string Category, string Description)> text,
        IEnumerable<MusicToolInfo>? tools = null)
    {
        var list = (tools ?? All).ToList();
        var terms = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) return list;
        return list
            .Select((tool, order) =>
            {
                var (name, category, description) = text(tool);
                (int Weight, string Text)[] fields =
                [
                    (4, Normalize(name + " " + tool.Id.Replace('-', ' '))),
                    (3, Normalize(string.Join(" ", tool.Keywords))),
                    (2, Normalize(category)),
                    (1, Normalize(description)),
                ];
                var score = 0.0;
                foreach (var term in terms)
                {
                    var best = fields.Max(field => field.Weight * Fit(term, field.Text));
                    if (best == 0) return (Tool: tool, Score: -1.0, Order: order);
                    score += best;
                }
                return (Tool: tool, Score: score, Order: order);
            })
            .Where(match => match.Score > 0)
            .OrderByDescending(match => match.Score).ThenBy(match => match.Order)
            .Select(match => match.Tool)
            .ToList();
    }

    // Full-width forms fold to their usual ones and punctuation counts as a space, so 「ＦＬＡＣ，封面」 searches like "flac 封面".
    public static string Normalize(string? text)
    {
        var folded = (text ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(folded.Length);
        var space = false;
        foreach (var character in folded)
        {
            var category = char.GetUnicodeCategory(character);
            var separator = char.IsWhiteSpace(character) || char.IsPunctuation(character) || char.IsSymbol(character) ||
                category is UnicodeCategory.Control;
            if (separator) { space = builder.Length > 0; continue; }
            if (space) { builder.Append(' '); space = false; }
            builder.Append(character);
        }
        return builder.ToString();
    }

    private static bool IsHan(char character) => character is >= '㐀' and <= '鿿' or >= '豈' and <= '﫿';

    // 1 when the word appears as written; a Chinese phrase of three or more characters scores half
    // when most of its two-character pieces appear, since people word one problem in different orders.
    private static double Fit(string term, string text)
    {
        if (text.Contains(term, StringComparison.Ordinal)) return 1;
        if (term.Length < 3 || !term.Any(IsHan)) return 0;
        var pairs = Enumerable.Range(0, term.Length - 1).Select(i => term.Substring(i, 2)).ToArray();
        return pairs.Count(pair => text.Contains(pair, StringComparison.Ordinal)) / (double)pairs.Length >= 0.6 ? 0.5 : 0;
    }
}
