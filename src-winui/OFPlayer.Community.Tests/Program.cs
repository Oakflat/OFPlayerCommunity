using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OFPlayer.Community.Services;
using OFPlayer.WinUI.Core.Appearance;
using OFPlayer.WinUI.Core.Catalog;
using OFPlayer.WinUI.Core.Immersive;
using OFPlayer.WinUI.Core.Lyrics;
using OFPlayer.WinUI.Core.MusicTools;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer.WinUI.Core.Stats;
using OFPlayer.WinUI.Core.Storage;
using OFPlayer.WindowsMedia;

var root = Path.Combine(Path.GetTempPath(), "ofplayer-community-managed-" + Guid.NewGuid());
Directory.CreateDirectory(root);
var checks = new List<string>();
void Check(bool value, string label) { if (!value) throw new Exception(label); checks.Add(label); }
try {
    var clock = new Clock { Now = DateTimeOffset.Parse("2026-10-25T12:00:00Z") };
    var success = new Handler();
    await using (var activity = new DailyActivity(Path.Combine(root, "success"), clock, success)) {
        await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => activity.RecordAsync()));
        Check(success.Payloads.Count == 1, "Concurrent activity sends once per UTC day");
        for (var i = 0; i < 1000; ++i) await activity.RecordAsync();
        Check(success.Payloads.Count == 1, "Playing ticks use the cached daily gate");
        var body = success.Payloads[0];
        Check(body.Select(p => p.Key).Order().SequenceEqual(new[] { "appVersion", "dailyId", "day", "platform", "releaseChannel" }), "Payload contains only the declared minimal fields");
        Check(body["dailyId"]!.GetValue<string>().Length == 64 && success.CookieSeen == false, "Daily identity is random and no cookie is attached");
        clock.Now = clock.Now.AddDays(1);
        await activity.RecordAsync();
        Check(success.Payloads.Count == 2 && body["dailyId"]!.ToString() != success.Payloads[1]["dailyId"]!.ToString(), "Next UTC day rotates identity during activity");
    }
    var restart = new Handler();
    await using (var activity = new DailyActivity(Path.Combine(root, "success"), clock, restart)) {
        await activity.RecordAsync();
        Check(restart.Payloads.Count == 0, "Restart does not resend the same day");
    }
    var offline = new Handler { Offline = true };
    await using (var activity = new DailyActivity(Path.Combine(root, "offline"), clock, offline)) {
        await activity.RecordAsync(); await activity.RecordAsync();
        Check(offline.Payloads.Count == 1, "Offline failure is contained and backs off");
        offline.Offline = false; clock.Now = clock.Now.AddHours(1); await activity.RecordAsync();
        Check(offline.Payloads.Count == 2 && offline.Payloads[0]["dailyId"]!.ToString() == offline.Payloads[1]["dailyId"]!.ToString(), "Retry retains daily identity for server deduplication");
    }
    var busy = new Handler { Status = HttpStatusCode.ServiceUnavailable, Retry = TimeSpan.FromHours(24) };
    await using (var activity = new DailyActivity(Path.Combine(root, "busy"), clock, busy)) {
        await activity.RecordAsync(); clock.Now = clock.Now.AddHours(12); await activity.RecordAsync();
        Check(busy.Payloads.Count == 1, "Server backoff persists across UTC day boundary");
    }
    var afterBusy = new Handler();
    await using (var activity = new DailyActivity(Path.Combine(root, "busy"), clock, afterBusy)) {
        await activity.RecordAsync(); Check(afterBusy.Payloads.Count == 0, "Server pause survives process restart");
    }
    var local = Path.Combine(root, "local.mp4"); await File.WriteAllBytesAsync(local, [0]);
    Check(LocalMediaPath.Validate(local) == local, "Existing local drive path accepted");
    foreach (var path in new[] { "https://example.invalid/video.mp4", @"\\server\share\video.mp4", @"\\?\C:\video.mp4", @"C:video.mp4", @"C:\video.mp4:stream", "relative.mp4" }) {
        try { LocalMediaPath.Validate(path); throw new Exception("Accepted non-local path: " + path); }
        catch (ArgumentException) { }
    }
    Check(true, "Remote, UNC, device, relative and alternate-stream video inputs rejected");
    await CheckPresentationAsync(root, Check);
    Console.WriteLine(JsonSerializer.Serialize(new { passed = checks.Count, failed = 0, checks, scope = "temporary fixtures and fake HTTP only" }, new JsonSerializerOptions { WriteIndented = true }));
} finally { Directory.Delete(root, true); }

static async Task CheckPresentationAsync(string root, Action<bool, string> check)
{
    var instant = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.FromHours(9));
    check(ListeningCalendar.TimezoneOffsetMinutes(instant) == -540 &&
          ListeningCalendar.TimezoneOffsetMinutes(instant.ToOffset(TimeSpan.FromHours(-3.5))) == 210,
        "Listening calendar sends host offsets for both sides of UTC");
    check(ListeningCalendar.TryParseDate("2024-02-29", out var leapDay) && leapDay == new DateOnly(2024, 2, 29) &&
          !ListeningCalendar.TryParseDate("2026-02-29", out _) && !ListeningCalendar.TryParseDate("02/28/2026", out _),
        "Listening calendar accepts only valid ISO dates");
    check(ListeningCalendar.ColumnWidth(360, 7, weekly: true, rasterScale: 1.5) == 22 &&
          ListeningCalendar.ColumnWidth(360, 7, weekly: false, rasterScale: 1.5) == 50 &&
          ListeningCalendar.ColumnWidth(25, 7, weekly: false, rasterScale: 1.25) == 1.6,
        "Listening calendar grid fits the viewport and snaps columns to device pixels");

    check(PlaybackSelection.FollowsPlayback(null, "previous", "active") &&
          PlaybackSelection.FollowsPlayback("previous", "previous", "active") &&
          PlaybackSelection.FollowsPlayback("active", "previous", "active") &&
          !PlaybackSelection.FollowsPlayback("pinned", "previous", "active"),
        "Playback selection follows the playing row and preserves unrelated picks");

    using var capsuleJson = JsonDocument.Parse("""{"opacity":60.5,"width":"song","locked":true,"whenPaused":"always"}""");
    var appearance = CapsuleAppearance.FromJson(capsuleJson.RootElement);
    check(appearance.Opacity == 61 && appearance.Width == "line" && appearance.Locked &&
          appearance.WhenPaused == "always" && CapsuleAppearance.FromJson(JsonSerializer.SerializeToElement(appearance.ToJson())) == appearance,
        "Capsule appearance reads legacy widths and round-trips locked and mini preferences");
    var mini = CapsuleLayoutMetrics.ComputeShape(appearance, true, true, false, false, "Track");
    var expanded = CapsuleLayoutMetrics.ComputeShape(appearance, true, true, true, false, "Track");
    var scrubbing = CapsuleLayoutMetrics.ComputeShape(appearance, true, false, false, true, "Track");
    check(mini.IsMini && mini.Width == CapsuleLayoutMetrics.MiniSize && !mini.HasExpandedHitRegion &&
          !expanded.IsMini && expanded.HasExpandedHitRegion && expanded.Width >= CapsuleLayoutMetrics.ExpandedMinWidth &&
          !scrubbing.IsMini && expanded.Height == expanded.Metrics.RowHeight + CapsuleLayoutMetrics.ControlRowHeight,
        "Capsule expands for controls and suppresses the mini shape during scrubbing");
    check(CapsuleLayoutMetrics.ComputeLineWidth(appearance with { Width = "fixed" }, "Track") == CapsuleLayoutMetrics.FixedWidth &&
          CapsuleLayoutMetrics.ComputeLineWidth(appearance, null, 10_000) == CapsuleLayoutMetrics.LineMaxWidth,
        "Capsule line layout observes fixed width and long-text bounds");

    check(ContentBackdrop.Kinds.SequenceEqual([ContentBackdrop.Plain, ContentBackdrop.DeepAcrylic, ContentBackdrop.Cover]),
        "Community backdrop offers Plain, Deep Acrylic and Cover");
    using var backdropJson = JsonDocument.Parse("""{"contentBackdrop":{"kind":"deep-acrylic","strength":5000000000,"blur":-2,"barClarity":101}}""");
    var acrylic = ContentBackdrop.FromPreferences(backdropJson.RootElement);
    check(acrylic.Kind == ContentBackdrop.DeepAcrylic && acrylic.Strength == 100 && acrylic.SurfaceOpacity == 0 &&
          acrylic.Blur == 0 && acrylic.BarClarity == 100 && acrylic.BarFrost == (0.1, 0.3) &&
          (acrylic with { Kind = ContentBackdrop.Plain }).SurfaceOpacity == 1,
        "Community backdrop clamps saved settings and keeps the plain surface opaque");
    using var legacy = JsonDocument.Parse("""{"kind":"image","imageFile":"picture.png","strength":5}""");
    var cover = ContentBackdrop.FromJson(legacy.RootElement);
    check(cover.Kind == ContentBackdrop.Cover && cover.ImageFile.Length == 0 && cover.Strength == 10 &&
          ContentBackdrop.FromJson(JsonSerializer.SerializeToElement(cover.ToJson())) == cover,
        "Legacy image backdrops persist as Cover without the custom path");

    var offsetsPath = Path.Combine(root, "lyrics", "offsets.json");
    var offsets = new LyricsOffsetStore(offsetsPath);
    offsets.SetOffset("track", 77_000);
    offsets = new LyricsOffsetStore(offsetsPath);
    check(offsets.GetOffset("track") == LyricsOffsetStore.MaximumOffsetMs && offsets.GetOffset("other") == 0,
        "Lyric offsets clamp and survive reopening the store");
    offsets.SetOffset("track", 0);
    check(new LyricsOffsetStore(offsetsPath).GetOffset("track") == 0, "Clearing a lyric offset persists");
    const string lrc = "[ti:Fixture]\r\n[00:00.05][00:01.25]line [00:02.00]\r\n";
    const string shifted = "[ti:Fixture]\r\n[00:00.00][00:01.15]line [00:02.00]\r\n";
    check(LrcOffsetWriter.Shift(lrc, -100) == shifted,
        "LRC offset moves leading timestamps, clamps at zero and preserves metadata and lyric text");
    var lrcPath = Path.Combine(root, "fixture.lrc");
    await File.WriteAllTextAsync(lrcPath, lrc, Encoding.Unicode);
    await LrcOffsetWriter.WriteAsync(lrcPath, -100);
    check((await File.ReadAllBytesAsync(lrcPath)).SequenceEqual(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(shifted))),
        "LRC rewrite preserves UTF-16 BOM and line endings");

    string[] order = ["a", "b", "c", "d"];
    check(TrackSelectionRange.ComputeRange(order, "d", "b").SequenceEqual(["b", "c", "d"]) &&
          TrackSelectionRange.ComputeRange(order, "stale", "c").SequenceEqual(["c"]) &&
          TrackSelectionRange.ComputeRange(order, "b", "stale").Count == 0,
        "Range selection follows display order and handles stale IDs");
    check(ShuffleQueueOrder.RestoreOrder(["a", "b", "a", "c"], ["c", "manual", "a", "a"]).SequenceEqual(["a", "manual", "a", "c"]),
        "Ending shuffle restores surviving IDs while retaining duplicates and manual slots");
    var upcoming = UpcomingTracks.Resolve(order, "c", "all", 2);
    var unwrapped = UpcomingTracks.Resolve(order, "c", "none", 5);
    check(upcoming.Total == 3 && upcoming.TrackIds.SequenceEqual(["d", "a"]) &&
          unwrapped.Total == 1 && unwrapped.TrackIds.SequenceEqual(["d"]) &&
          UpcomingTracks.Resolve(order, "missing", "none", 1).TrackIds.SequenceEqual(["a"]),
        "Up Next reports the full remainder and applies repeat, limits and missing-current behavior");

    var lastChristmasDay = new DateTime(2026, 12, 26);
    check(ChristmasTheme.IsActive(ChristmasTheme.Auto, lastChristmasDay) &&
          !ChristmasTheme.IsActive(ChristmasTheme.Auto, lastChristmasDay.AddDays(1)) &&
          ChristmasTheme.ChoosePreference(false, lastChristmasDay) == ChristmasTheme.Off &&
          ChristmasTheme.ChoosePreference(true, lastChristmasDay.AddDays(1)) == ChristmasTheme.On &&
          SceneArt.Embedded.Rows.Count > 0,
        "Christmas preferences follow the date window and the scene resource loads");
    UpNextTrack[] matches = [new("artist", "Other", "Blue", "", 30), new("substring", "Deep Blue", "", "", 30),
        new("prefix", "Blue Sky", "", "", 30)];
    check(ImmersiveUpNextSearch.RankTracks(matches, " \u3000BLUE ").Select(track => track.Id).SequenceEqual(["prefix", "substring", "artist"]) &&
          ImmersiveUpNextSearch.HighlightParts("Deep Blue", "blue").SequenceEqual([new("Deep ", false), new("Blue", true)]) &&
          ImmersiveUpNextSearch.StepSelection(0, matches.Length, -1) == 2,
        "Immersive Up Next ranks title matches, highlights original text and wraps keyboard selection");

    const string subtitle = "1\r\n00:00:01,000 --> 00:00:02,000\r\n\u5B57\u5E55\r\n";
    var utf8Bom = new UTF8Encoding(true);
    var expected = utf8Bom.GetPreamble().Concat(utf8Bom.GetBytes(subtitle)).ToArray();
    var gb18030 = CodePagesEncodingProvider.Instance.GetEncoding("gb18030")!;
    (string Label, string EncodingName, byte[] Bytes)[] encoded =
    [
        ("UTF-8 BOM", "auto", expected),
        ("UTF-8", "auto", Encoding.UTF8.GetBytes(subtitle)),
        ("GB18030", "gb18030", gb18030.GetBytes(subtitle)),
        ("UTF-16 LE", "auto", Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(subtitle)).ToArray()),
        ("UTF-16 BE", "auto", Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes(subtitle)).ToArray()),
    ];
    foreach (var (label, encodingName, bytes) in encoded)
        check(SubtitleTextEncoding.NormalizeToUtf8WithBom(bytes, encodingName).SequenceEqual(expected),
            $"{label} subtitle normalizes to one UTF-8 BOM");

    var paths = ClientDataPaths.Resolve(null, root);
    var explicitPaths = ClientDataPaths.Resolve(Path.Combine(root, "override"), root);
    check(paths.Root == Path.Combine(root, "ofplayer-community") && paths.VideoRoot == paths.Root &&
          !paths.HasExplicitOverride && explicitPaths.HasExplicitOverride && explicitPaths.VideoRoot == explicitPaths.Root,
        "Desktop and video data use the isolated Community root");
    check(new MusicToolsClient().WorkerPath == Path.Combine(AppContext.BaseDirectory, "native", "ofplayer-music-tools.exe"),
        "The bundled music tools worker resolves relative to the application");
}

sealed class Clock : TimeProvider { public DateTimeOffset Now; public override DateTimeOffset GetUtcNow() => Now; }
sealed class Handler : HttpMessageHandler
{
    public List<JsonObject> Payloads { get; } = [];
    public bool Offline, CookieSeen;
    public HttpStatusCode Status = HttpStatusCode.NoContent;
    public TimeSpan? Retry;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri!.AbsoluteUri != "https://api.ofplayer.org/v1/telemetry/activity") throw new Exception("Unexpected endpoint");
        CookieSeen |= request.Headers.Contains("Cookie");
        Payloads.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject());
        if (Offline) throw new HttpRequestException("Offline fixture");
        var response = new HttpResponseMessage(Status);
        if (Retry is { } delay) response.Headers.RetryAfter = new RetryConditionHeaderValue(delay);
        return response;
    }
}
