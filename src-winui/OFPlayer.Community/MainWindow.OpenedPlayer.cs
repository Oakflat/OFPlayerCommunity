using System.ComponentModel;
using OFPlayer_WinUI.Services;

namespace OFPlayer.Community;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource openedLifetime = new();

    internal void InitializeOpenedPlayer(string? firstFile)
    {
        OpenedPlayer.AcquireOutput = AcquireOpenedOutputAsync;
        Closed += (_, _) => CloseOpenedPlayer();
        bool Post(string path) => DispatcherQueue.TryEnqueue(async () =>
        {
            if (closing) return;
            RestoreFromTray();
            ShowPage(ShellPage.Opened);
            await OpenedPlayer.OpenAsync(path);
        });
        _ = Task.Run(() => OpenedFiles.ListenAsync(Post, openedLifetime.Token));
        if (firstFile is not null) Post(firstFile);
    }

    private void CloseOpenedPlayer()
    {
        if (openedLifetime.IsCancellationRequested) return;
        openedLifetime.Cancel();
        OpenedPlayer.CloseFile();
    }

    private async Task AcquireOpenedOutputAsync()
    {
        if (!model.IsConnected)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object? sender, PropertyChangedEventArgs e) { if (model.IsConnected) ready.TrySetResult(); }
            model.PropertyChanged += Changed;
            try { if (!model.IsConnected) await ready.Task.WaitAsync(TimeSpan.FromSeconds(20), openedLifetime.Token); }
            finally { model.PropertyChanged -= Changed; }
        }
        if (closing || shellPage != ShellPage.Opened) throw new OperationCanceledException();
        await model.SuspendForVideoAsync();
        if (closing || shellPage != ShellPage.Opened) throw new OperationCanceledException();
        media?.Dispose();
        media = null;
    }

    private void LeaveOpenedPlayer()
    {
        OpenedPlayer.CloseFile();
        if (!closing)
        {
            try { media ??= new SystemMediaSession(Hwnd, DispatcherQueue, model); }
            catch (Exception error) { PreviewLog.Write($"system media restore failed: {error.GetType().Name}"); }
        }
    }
}
