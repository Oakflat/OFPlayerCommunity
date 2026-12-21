using System.Globalization;
using System.Text.Json;
using OFPlayer.WinUI.Core;
using OFPlayer.WinUI.Core.Catalog;
using OFPlayer.WinUI.Core.Immersive;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer.WinUI.Core.Protocol;
using OFPlayer.WinUI.Core.Scraper;
using OFPlayer.WinUI.Core.Transport;

if (args.Length != 1) throw new ArgumentException("Pass the current Community host executable.");
var fixture = Directory.CreateTempSubdirectory("ofplayer-community-csharp-");
var root = Path.Combine(fixture.FullName, "data");
var checks = new List<string>();
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    checks.Add(description);
}

try
{
    var transport = new StdioHostTransport(new() { ExecutablePath = Path.GetFullPath(args[0]), DataRoot = root });
    await using (var client = new NativeHostClient(transport))
    {
        Task<JsonElement> Call(string command, object? payload = null) =>
            client.SendAsync(command, payload, CancellationToken.None);

        await client.ConnectAsync(CancellationToken.None);
        Check(client.Handshake?.DataRoot == root && client.State == NativeHostState.Ready,
            "Handshake established the requested Community session");

        var catalog = await Call("desktop_catalog_load_structure", new { includeRevision = true });
        var libraries = catalog.GetProperty("libraries");
        Check(libraries.GetArrayLength() > 0 &&
              ulong.TryParse(catalog.GetProperty("catalogRevision").GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out _),
            "Catalog structure includes its initial library and decimal revision");
        var libraryId = libraries[0].GetProperty("id").GetString();
        var library = new { activeLibrary = libraryId };

        var wav = Path.Combine(fixture.FullName, "fixture.wav");
        WriteFixtureWave(wav);
        var imported = await Call("desktop_library_import_files", new { libraryId, files = new[] { new { sourcePath = wav } } });
        var trackId = imported.GetProperty("importedTracks")[0].GetProperty("id").GetString()!;
        await Call("desktop_catalog_update_track", new { trackId, patch = new { album = "Fixture album", title = "Fixture song", year = 2022 } });

        var albumYears = AlbumYearSummary.Parse(await Call("desktop_catalog_album_year_summary", library));
        Check(albumYears.LibraryId == libraryId &&
              albumYears.Groups.Any(group => group.Label == "Fixture album" && group.TrackCount == 1) &&
              albumYears.YearFacets.SequenceEqual([new AlbumYearFacet(2022, 1)]),
            "Album-year projection includes the imported album and its tagged year");
        var metadata = StoredAudioMetadataOverview.Parse(await Call("library_get_stored_metadata_overview", library));
        Check(metadata.LibraryId == libraryId && metadata.CatalogRevision == albumYears.CatalogRevision &&
              metadata.TotalTrackCount == 1 && metadata.Formats.Any(bucket => bucket.Key == "wav" && bucket.Count == 1),
            "Stored metadata histogram counts the fixture WAV at the same catalog revision");

        var providers = ScraperProviderDescriptor.ParseList(await Call("scraper_list_providers"));
        Check(providers.Any(provider => provider.Id == "music-brainz" && provider.Capabilities.Contains("albumMetadata")),
            "Scraper provider list includes local metadata provider descriptors");
        var config = PublicScraperConfig.Parse(await Call("scraper_get_config"));
        Check(config.Providers.Select(provider => provider.Id).Order().SequenceEqual(providers.Select(provider => provider.Id).Order()) &&
              config.Providers.All(provider => !provider.HasApiKey && !provider.HasClientId && !provider.HasClientSecret),
            "Scraper configuration exposes fresh provider settings and credential flags");

        var audio = AudioEngineStatus.Parse(await Call("playback_get_audio_engine"));
        Check(audio.CanSelect(audio.PreferredEngine) && audio.Engines.Any(engine => engine.Id == "wasapi-shared"),
            "Audio engine status parses Community WASAPI shared and the selected engine");
        string[] requested = ["missing-track", trackId, trackId];
        var queue = ImmersiveUpNextSearch.ParseTracks(await Call("playback_session_queue_track_metadata", new { trackIds = requested }));
        Check(queue.Select(track => track.Id).SequenceEqual(requested) && queue[0].Title == requested[0] &&
              queue[0].DurationSeconds == 0 && queue[1].Title == "Fixture song" && queue[1].DurationSeconds == 1,
            "Queue metadata preserves order, missing rows, duplicate IDs and duration units");

        string[] excluded = ["license_identity", "mobile_handoff_start_host", "connect_start",
            "together_control_start", "cloud_upload", "assistant_tool_call", "account_login"];
        foreach (var command in excluded)
        {
            try
            {
                await Call(command);
                throw new InvalidOperationException($"The host accepted excluded command {command}.");
            }
            catch (HostCommandException error) when (error.Code == "unknown-command" && error.Command == command)
            {
                Check(client.State == NativeHostState.Ready, $"{command} rejected with unknown-command while the session stayed ready");
            }
        }

        await Call("desktop_preferences_save", new { patch = new { theme = "dark" } });
        var preferences = await Call("desktop_preferences_load");
        Check(preferences.GetProperty("preferences").GetProperty("theme").GetString() == "dark",
            "Preferences round-trip after rejected commands");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var playbackSeen = false;
        var importSeen = false;
        long lastSequence = 0;
        await foreach (var update in client.ReadEventsAsync(timeout.Token))
        {
            if (update.SessionId != client.SessionId || update.Sequence <= lastSequence)
                throw new InvalidOperationException("Invalid event session or sequence.");
            lastSequence = update.Sequence;
            if (update.Name == "playback.state") playbackSeen |= update.Data.TryGetProperty("session", out _);
            if (update.Name == HostEvent.ImportProgress) importSeen |= update.Data.TryGetProperty("phase", out _);
            if (playbackSeen && importSeen) break;
        }
        Check(playbackSeen && importSeen, "Real playback and import events arrive in session order");
    }

    Check(!transport.IsRunning, "Graceful shutdown leaves no native child running");
}
finally
{
    fixture.Delete(recursive: true);
}

Console.WriteLine(JsonSerializer.Serialize(new { passed = checks.Count, failed = 0, checks }, new JsonSerializerOptions { WriteIndented = true }));

static void WriteFixtureWave(string path)
{
    const int sampleRate = 8000;
    const int dataSize = sampleRate * sizeof(short);
    using var output = new BinaryWriter(File.Create(path));
    output.Write("RIFF"u8);
    output.Write(36 + dataSize);
    output.Write("WAVEfmt "u8);
    output.Write(16);
    output.Write((short)1);
    output.Write((short)1);
    output.Write(sampleRate);
    output.Write(sampleRate * sizeof(short));
    output.Write((short)sizeof(short));
    output.Write((short)16);
    output.Write("data"u8);
    output.Write(dataSize);
    output.Write(new byte[dataSize]);
}
