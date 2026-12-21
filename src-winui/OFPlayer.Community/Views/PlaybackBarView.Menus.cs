using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views;

public sealed partial class PlaybackBarView
{
    private async Task OpenListeningStatsAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.OpenListeningStatsAsync");
        if (viewModel is null) return;
        var dialog = new ListeningStatsDialog { XamlRoot = XamlRoot };
        dialog.Initialize(viewModel.LoadStatsSnapshotAsync);
        await dialog.ShowAsync();
    }

    private void OpenMoreMenu(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("PlaybackBarView.xaml.OpenMoreMenu");
        if (viewModel is null) return;

        var text = Localization.Get;
        var flyout = new MenuFlyout();

        MenuFlyoutItem Item(string label, string glyph, Action action)
        {
            var item = new MenuFlyoutItem { Text = label, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => action();
            return item;
        }

        if (toolTier < 1) flyout.Items.Add(Item(text(viewModel.IsLyricsVisible ? "player.lyrics.hide" : "player.lyrics"), "\uED1E", () => ToggleLyrics(this, new RoutedEventArgs())));
        if (toolTier < 2) flyout.Items.Add(Item(text("player.queue"), "\uE8FD", () => QueueRequested?.Invoke(this, EventArgs.Empty)));
        if (toolTier < 1) flyout.Items.Add(Item(text("player.immersive"), "\uE740", () => ImmersiveRequested?.Invoke(this, EventArgs.Empty)));
        flyout.Items.Add(Item(text("player.details"), "\uE946", () => DetailsRequested?.Invoke(this, EventArgs.Empty)));
        flyout.Items.Add(new MenuFlyoutSeparator());

        var stats = new MenuFlyoutItem { Text = text("player.stats") };
        stats.Click += async (_, _) => await OpenListeningStatsAsync();
        flyout.Items.Add(stats);

        var capsule = new ToggleMenuFlyoutItem
        {
            Text = text("player.capsule"),
            IsChecked = CapsuleWindow.IsOpen,
        };
        capsule.Click += (_, _) =>
        {
            if (CapsuleWindow.IsOpen) CapsuleWindow.HideIfOpen();
            else CapsuleWindow.ShowOrActivate();
        };
        flyout.Items.Add(capsule);

        flyout.ShowAt(BarMoreButton);
    }

    private async void OpenDevices(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("PlaybackBarView.xaml.OpenDevices");
        if (viewModel is null) return;

        if (viewModel.OutputDevices.Count == 0) await viewModel.RefreshOutputDevicesAsync();
        else _ = viewModel.RefreshOutputDevicesAsync();

        var flyout = new MenuFlyout();
        AddDeviceItems(flyout.Items);
        flyout.ShowAt(DeviceButton, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.RightEdgeAlignedBottom,
        });
    }

    private void AddDeviceItems(IList<MenuFlyoutItemBase> items)
    {
        if (viewModel is not { } model) return;
        var systemDefault = new RadioMenuFlyoutItem
        {
            Text = Localization.Get("player.output.system"),
            GroupName = "output-device",
            IsChecked = model.OutputUsesSystemDefault,
        };
        systemDefault.Click += async (_, _) => await model.SetOutputDeviceAsync(null);
        items.Add(systemDefault);

        var activeId = model.ActiveOutputDeviceId;
        foreach (var device in model.OutputDevices)
        {
            if (device.Id is "wasapi-exclusive:default" or "xaudio2:default") continue;
            var item = new RadioMenuFlyoutItem
            {
                Text = device.DisplayName,
                GroupName = "output-device",
                IsChecked = !model.OutputUsesSystemDefault && device.Id == activeId,
            };
            var deviceId = device.Id;
            item.Click += async (_, _) => await model.SetOutputDeviceAsync(deviceId);
            items.Add(item);
        }

        items.Add(new MenuFlyoutSeparator());
        var recover = new MenuFlyoutItem { Text = Localization.Get("player.output.restart") };
        recover.Click += async (_, _) => await model.RecoverOutputAsync();
        items.Add(recover);
    }
}
