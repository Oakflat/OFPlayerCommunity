using System.Diagnostics;
using System.Text;

namespace OFPlayer.WinUI.Core.MusicTools;

/// <summary>One stateless worker per task. This never connects to the player host or its data root.</summary>
public sealed class MusicToolsClient
{
    public string WorkerPath { get; }
    public MusicToolsClient(string? workerPath = null) => WorkerPath = workerPath
        ?? Path.Combine(AppContext.BaseDirectory, "native", "ofplayer-music-tools.exe");

    public async Task<MusicToolResult> RunAsync(MusicToolRequest request, IProgress<MusicToolProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var line = MusicToolsProtocol.SerializeRequest(request);
        if (!File.Exists(WorkerPath)) throw new MusicToolsException("worker_missing", "The music tools component is missing from this installation.");
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = WorkerPath, WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(WorkerPath))!,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            },
        };
        var started = false;
        Task stderr = Task.CompletedTask;
        Lazy<Task<bool>>? cancellationWork = null;
        MusicToolEvent? terminal = null;
        try
        {
            started = process.Start();
            if (started) Transport.OwnedChildProcessGroup.Attach(process);
            if (!started) throw new MusicToolsException("worker_start_failed", "The music tools component could not start.");
            stderr = DrainDiagnosticsAsync(process.StandardError);
            process.StandardInput.AutoFlush = true;
            await process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
            cancellationWork = new Lazy<Task<bool>>(() => CancelWorkerAsync(process), LazyThreadSafetyMode.ExecutionAndPublication);
            using var registration = cancellationToken.Register(() => _ = cancellationWork.Value);
            // Keep draining after cancellation so the worker can report already published files.
            // The cancellation task bounds this read by terminating an uncooperative process tree.
            await foreach (var response in ReadLinesAsync(process.StandardOutput, CancellationToken.None).ConfigureAwait(false))
            {
                var item = MusicToolsProtocol.ParseEvent(response, request.Id);
                if (terminal is not null) throw new MusicToolsException("protocol_error", "The music tools worker returned more than one terminal event.");
                if (item.Type == "progress") { if (!cancellationToken.IsCancellationRequested) progress?.Report(item.Progress!); }
                else terminal = item;
            }
            // A completed response must belong to a completed process, not a detached job.
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
                throw new MusicToolsCancelledException(CompletedFiles(terminal), await cancellationWork.Value.ConfigureAwait(false), cancellationToken);
            if (terminal is null) throw new MusicToolsException("worker_closed", "The music tools worker stopped before returning a result.");
            if (terminal.Type == "error") throw new MusicToolsException(terminal.ErrorCode!, terminal.ErrorMessage!, terminal.Completed);
            if (process.ExitCode != 0) throw new MusicToolsException("worker_failed", "The music tools worker did not finish successfully.");
            return terminal.Result!;
        }
        catch (MusicToolsCancelledException) { throw; }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Keep the cooperative grace period even though the stdout reader has been cancelled.
            var forced = started && await (cancellationWork?.Value ?? CancelWorkerAsync(process)).ConfigureAwait(false);
            throw new MusicToolsCancelledException(CompletedFiles(terminal), forced, cancellationToken);
        }
        finally
        {
            if (started)
            {
                TryKill(process);
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch (Exception exception) when (exception is InvalidOperationException or TimeoutException) { }
                try { await stderr.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or TimeoutException) { }
            }
        }
    }

    private static MusicToolCompletedItem[] CompletedFiles(MusicToolEvent? terminal)
    {
        if (terminal?.Completed is { Length: > 0 } completed) return completed;
        return terminal?.Result?.Outputs.Where(item => item.ValueKind == System.Text.Json.JsonValueKind.String)
            .Select(item => new MusicToolCompletedItem("", item.GetString()!)).ToArray() ?? [];
    }

    private static async Task<bool> CancelWorkerAsync(Process process)
    {
        try
        {
            if (process.HasExited) return false;
            await process.StandardInput.WriteLineAsync("{\"cancel\":true}").WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException or TimeoutException)
        { }
        return TryKill(process);
    }

    private static bool TryKill(Process process)
    {
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); return true; } }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        return false;
    }

    private static async Task DrainDiagnosticsAsync(StreamReader reader)
    {
        // Drain without storing private input paths or allowing stderr to block the worker.
        var buffer = new char[2048];
        while (await reader.ReadAsync(buffer).ConfigureAwait(false) > 0) { }
    }

    private static async IAsyncEnumerable<string> ReadLinesAsync(StreamReader reader,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            for (var index = 0; index < read; index++)
            {
                var character = buffer[index];
                if (character == '\n')
                {
                    var value = line.ToString().TrimEnd('\r');
                    line.Clear();
                    if (value.Length > 0) yield return value;
                }
                else
                {
                    line.Append(character);
                    if (line.Length > MusicToolsProtocol.MaximumLineBytes)
                        throw new MusicToolsException("protocol_error", "The music tools response exceeds its size limit.");
                }
            }
        }
        if (line.Length > 0) throw new MusicToolsException("protocol_error", "The music tools worker returned an incomplete response.");
    }
}
