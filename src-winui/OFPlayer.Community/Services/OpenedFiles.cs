using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OFPlayer_WinUI.Services;

internal sealed record OpenedFile(string Path, long Position, long Duration, DateTimeOffset Opened)
{
    [JsonIgnore]
    public string Title => System.IO.Path.GetFileName(Path);

    [JsonIgnore]
    public string DisplayTitle
    {
        get
        {
            var stem = System.IO.Path.GetFileNameWithoutExtension(Path);
            return string.IsNullOrWhiteSpace(stem) ? Title : stem;
        }
    }

    [JsonIgnore]
    public string FolderName
    {
        get
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (string.IsNullOrEmpty(directory)) return "";
            var name = System.IO.Path.GetFileName(directory.TrimEnd('\\', '/'));
            return string.IsNullOrEmpty(name) ? directory : name;
        }
    }

    [JsonIgnore]
    public string ExtensionBadge => System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();

    [JsonIgnore]
    public bool IsVideo => OpenedFiles.IsVideoPath(Path);

    [JsonIgnore]
    public string MediaGlyph => IsVideo ? "\uE714" : "\uE8D6";

    [JsonIgnore]
    public string RemoveLabel => Localization.Get("common.remove") + " · " + DisplayTitle;

    [JsonIgnore]
    public string Progress => Position <= 0 ? "" : OpenedFiles.FormatTime(Position);

    [JsonIgnore]
    public string DurationText => Duration <= 0 ? "" : OpenedFiles.FormatTime(Duration);

    [JsonIgnore]
    public string ProgressSummary => (Position > 0, Duration > 0) switch
    {
        (true, true) => $"{OpenedFiles.FormatTime(Position)} / {OpenedFiles.FormatTime(Duration)}",
        (false, true) => OpenedFiles.FormatTime(Duration),
        (true, false) => OpenedFiles.FormatTime(Position),
        _ => "",
    };

    [JsonIgnore]
    public double ProgressRatio => Duration > 0 && Position > 0
        ? Math.Clamp((double)Position / Duration, 0, 1)
        : 0;
}

internal static class OpenedFiles
{
    internal static readonly string[] AudioExtensions =
        [".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".wma"];

    internal static readonly string[] VideoExtensions =
        [".mp4", ".m4v", ".mkv", ".mov", ".webm", ".avi", ".wmv"];

    internal static readonly string[] Extensions = [.. AudioExtensions, .. VideoExtensions];

    internal static bool IsVideoPath(string? path) =>
        !string.IsNullOrEmpty(path) &&
        VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    internal static bool Supported(string? path) => path is { Length: > 3 and < 32768 } && char.IsAsciiLetter(path[0]) &&
        path[1] == ':' && (path[2] == '\\' || path[2] == '/') &&
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    internal static string FormatTime(long milliseconds)
    {
        if (milliseconds <= 0) return "0:00";
        var span = TimeSpan.FromMilliseconds(milliseconds);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:D2}:{span.Seconds:D2}"
            : $"{span.Minutes}:{span.Seconds:D2}";
    }

    internal static string? LaunchPath()
    {
        var args = Environment.GetCommandLineArgs();
        if (args.Length == 2 && Supported(args[1])) return Path.GetFullPath(args[1]);
        try
        {
            var activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activation.Data is Windows.ApplicationModel.Activation.IFileActivatedEventArgs files &&
                files.Files.FirstOrDefault() is Windows.Storage.StorageFile f && Supported(f.Path))
                return f.Path;
        }
        catch (System.Runtime.InteropServices.COMException) { }
        return null;
    }

    private static string Pipe => "OFPlayer.Community.OpenFile." + WindowsIdentity.GetCurrent().User!.Value;

    internal static async Task ForwardAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new NamedPipeClientStream(".", Pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
        var bytes = System.Text.Encoding.UTF8.GetBytes(path);
        await client.WriteAsync(BitConverter.GetBytes(bytes.Length), timeout.Token).ConfigureAwait(false);
        await client.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
        var ack = new byte[1];
        await client.ReadExactlyAsync(ack, timeout.Token).ConfigureAwait(false);
        if (ack[0] != 1) throw new IOException("File activation was not accepted.");
    }

    internal static async Task ListenAsync(Func<string, bool> post, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(Pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(stop);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var header = new byte[4];
                await pipe.ReadExactlyAsync(header, timeout.Token);
                var count = BitConverter.ToInt32(header);
                if (count is < 1 or > 131072) continue;
                var body = new byte[count];
                await pipe.ReadExactlyAsync(body, timeout.Token);
                var path = System.Text.Encoding.UTF8.GetString(body);
                var ok = Supported(path) && post(path);
                await pipe.WriteAsync(new byte[] { ok ? (byte)1 : (byte)0 }, timeout.Token);
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
        }
    }
}

internal sealed class OpenedFileHistory
{
    private readonly string store = Path.Combine(ApplicationDataPaths.Root, "opened-media-history.json");
    private readonly Dictionary<string, OpenedFile> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object writeLock = new();
    private string? pendingJson;
    private bool writing;

    internal OpenedFileHistory()
    {
        if (File.Exists(store))
        {
            foreach (var entry in JsonSerializer.Deserialize<OpenedFile[]>(File.ReadAllText(store)) ?? [])
                if (OpenedFiles.Supported(entry.Path)) entries[entry.Path] = entry;
        }
    }

    internal int Count => entries.Count;

    internal OpenedFile? Latest() => entries.Values.OrderByDescending(x => x.Opened).FirstOrDefault();

    internal IEnumerable<OpenedFile> Search(string query, string mediaFilter = "all")
    {
        var needle = query?.Trim() ?? "";
        return entries.Values
            .Where(x => mediaFilter switch
            {
                "audio" => !x.IsVideo,
                "video" => x.IsVideo,
                _ => true,
            })
            .Where(x => string.IsNullOrEmpty(needle)
                || x.Title.Contains(needle, StringComparison.CurrentCultureIgnoreCase)
                || x.FolderName.Contains(needle, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(x => x.Opened);
    }

    internal OpenedFile? Find(string path) => entries.GetValueOrDefault(path);

    internal void Save(OpenedFile item, bool immediate = false)
    {
        entries[item.Path] = item;
        Persist(immediate);
    }

    internal void ReplacePath(string oldPath, OpenedFile replacement)
    {
        entries.Remove(oldPath);
        entries[replacement.Path] = replacement;
        Persist(immediate: true);
    }

    internal void Remove(string path)
    {
        entries.Remove(path);
        Persist(immediate: false);
    }

    internal void Clear()
    {
        entries.Clear();
        Persist(immediate: true);
    }

    internal void Flush()
    {
        string? snapshot;
        lock (writeLock)
        {
            snapshot = pendingJson;
            pendingJson = null;
        }
        if (snapshot is not null) WriteJson(snapshot);
    }

    private void Persist(bool immediate)
    {
        var json = JsonSerializer.Serialize(entries.Values);
        if (immediate)
        {
            lock (writeLock) pendingJson = null;
            WriteJson(json);
            return;
        }

        lock (writeLock)
        {
            pendingJson = json;
            if (writing) return;
            writing = true;
        }
        _ = Task.Run(PumpWrites);
    }

    private void PumpWrites()
    {
        while (true)
        {
            string? next;
            lock (writeLock)
            {
                next = pendingJson;
                pendingJson = null;
                if (next is null) { writing = false; return; }
            }
            try { WriteJson(next); }
            catch { }
        }
    }

    private void WriteJson(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(store)!);
        var temp = store + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, store, true);
    }
}
