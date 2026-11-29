#if DEBUG || OFPLAYER_DEV
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace OfPlayer.Development;

// App-local transport. Each independent distribution owns its copy so it can build standalone.
internal sealed class DevelopmentSession
{
    private readonly string instanceId = Guid.NewGuid().ToString("N");
    private readonly string directory;
    private readonly string target;
    private readonly Func<(bool Ready, bool Playing, bool Tray)> readState;
    private readonly Func<Task> quit;
    private readonly DispatcherQueueTimer timer;
    private readonly string startedTicks = Process.GetCurrentProcess().StartTime.ToFileTimeUtc().ToString();
    private readonly Queue<object> events = new();
    private readonly string? runId = Guid.TryParse(Environment.GetEnvironmentVariable("OFPLAYER_DEV_RUN"), out var run)
        ? run.ToString("N") : null;
    private (bool Ready, bool Playing, bool Tray)? previous;
    private string stage = "starting";
    private string? requestId;
    private long cursor;

    internal DevelopmentSession(string target, DispatcherQueue queue,
        Func<(bool, bool, bool)> readState, Func<Task> quit)
    {
        this.target = target;
        this.readState = readState;
        this.quit = quit;
        directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OFPlayer", "dev-sessions", instanceId);
        Directory.CreateDirectory(directory);
        timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.Tick += (_, _) => Tick();
        Publish("started");
        timer.Start();
    }

    private void Tick()
    {
        try
        {
            var state = readState();
            if (stage == "starting" && state.Ready) Phase("ready");
            else if (previous != state) Publish("state");
            var path = Path.Combine(directory, "quit.request");
            if (requestId != null || !File.Exists(path)) return;
            if (!Guid.TryParseExact(File.ReadAllText(path), "N", out var id)) return;
            requestId = id.ToString("N");
            _ = RequestExitAsync();
        }
        catch (IOException) { /* Retry discovery and state publication on the next tick. */ }
        catch (UnauthorizedAccessException) { timer.Stop(); }
    }

    private async Task RequestExitAsync()
    {
        try
        {
            Phase("accepted");
            await quit();
        }
        catch (Exception error)
        {
            Phase("failed." + error.GetType().Name);
        }
    }

    internal void Phase(string value)
    {
        if (stage.StartsWith("failed.", StringComparison.Ordinal)) return;
        stage = value;
        try { Publish(value); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Publish(string name)
    {
        var state = readState();
        var playing = stage != "cleaned" && state.Playing;
        var item = new { seq = ++cursor, time = DateTimeOffset.UtcNow, component = "window",
            name, requestId, connected = state.Ready, ready = state.Ready && stage == "ready",
            playing, tray = state.Tray };
        events.Enqueue(item);
        while (events.Count > 64) events.Dequeue();
        var assembly = typeof(DevelopmentSession).Assembly;
        var payload = new { protocol = 1, target, channel = "dev", instanceId, runId,
            buildId = assembly.ManifestModule.ModuleVersionId.ToString("N"), pid = Environment.ProcessId,
            startedTicks, expectedBuildId = Environment.GetEnvironmentVariable("OFPLAYER_DEV_BUILD_ID"),
            executable = Environment.ProcessPath, dataRoot = Environment.GetEnvironmentVariable("OFPLAYER_WINUI_DATA_ROOT"),
            configuration = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration,
            version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            stage, requestId, cursor, ready = state.Ready && stage == "ready", playing, tray = state.Tray,
            capabilities = new[] { "state", "logs", "quit" }, events };
        var current = Path.Combine(directory, $"state-{cursor:D20}.json");
        File.WriteAllText(current + ".tmp", JsonSerializer.Serialize(payload));
        File.Move(current + ".tmp", current);
        // A reader of the prior receipt cannot block publication of the final exit receipt.
        foreach (var obsolete in Directory.GetFiles(directory, "state-*.json").OrderDescending().Skip(4))
        {
            try { File.Delete(obsolete); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        previous = state;
    }
}
#endif
