using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;
using Windows.System;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.ViewModels;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views;

public sealed partial class LibraryPageView
{
    // ---- remote external library (D4) ----

    private async void RefreshRemoteClicked(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.RefreshRemoteClicked");
        if (viewModel is not null && viewModel.IsRemoteMode)
        {
            await viewModel.RefreshRemoteAsync();
        }
    }

    private void CloseRemoteClicked(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.CloseRemoteClicked");
        viewModel?.CloseRemote();
    }

    // ---- R4-4: remote library selection and honest pagination ----

    /// <summary>
    /// Mirrors the view model's library list into the selector without re-entering
    /// SelectionChanged (which would restart the listing we just loaded).
    /// </summary>
    private void SyncRemoteLibrarySelector(MainViewModel viewModel)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.SyncRemoteLibrarySelector");
        var desired = viewModel.RemoteLibraries.ToList();
        var sameShape = RemoteLibrarySelector.Items.Count == desired.Count;

        if (sameShape)
        {
            for (var index = 0; index < desired.Count; index++)
            {
                if (!ReferenceEquals(RemoteLibrarySelector.Items[index], desired[index]))
                {
                    sameShape = false;
                    break;
                }
            }
        }

        if (!sameShape)
        {
            suppressRemoteLibraryChange = true;

            try
            {
                RemoteLibrarySelector.Items.Clear();

                foreach (var library in desired)
                {
                    RemoteLibrarySelector.Items.Add(library);
                }
            }
            finally
            {
                suppressRemoteLibraryChange = false;
            }
        }

        var selected = viewModel.SelectedRemoteLibrary;

        if (!ReferenceEquals(RemoteLibrarySelector.SelectedItem, selected))
        {
            suppressRemoteLibraryChange = true;

            try
            {
                RemoteLibrarySelector.SelectedItem = selected;
            }
            finally
            {
                suppressRemoteLibraryChange = false;
            }
        }
    }

    private void RemoteLibrarySelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.RemoteLibrarySelectionChanged");

        if (suppressRemoteLibraryChange || viewModel is null)
        {
            return;
        }

        if (RemoteLibrarySelector.SelectedItem is RemoteLibraryItem library)
        {
            // The setter kicks off the listing for the newly selected library.
            viewModel.SelectedRemoteLibrary = library;
        }
    }

    private async void LoadMoreRemoteClicked(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.LoadMoreRemoteClicked");

        if (viewModel is not null && viewModel.IsRemoteMode)
        {
            await viewModel.LoadMoreRemoteAsync();
        }
    }

    private void PlayRemoteTrack(object sender, ItemClickEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.PlayRemoteTrack");
        if (viewModel is null || args.ClickedItem is not RemoteTrackItem track)
        {
            return;
        }

        _ = viewModel.PlayRemoteTrackAsync(track);
    }

    private void RebuildFormatSelector()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.RebuildFormatSelector");
        if (viewModel is null)
        {
            return;
        }

        var selected = viewModel.TypeFilter;
        FormatSelector.Items.Clear();
        FormatSelector.Items.Add(new ComboBoxItem { Content = Localization.Get("library.format.all"), Tag = string.Empty });

        foreach (var format in viewModel.AvailableFormats)
        {
            FormatSelector.Items.Add(new ComboBoxItem { Content = format.ToUpperInvariant(), Tag = format });
        }

        FitSelectorToOptions(FormatSelector);

        foreach (var item in FormatSelector.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string tag && tag == selected)
            {
                FormatSelector.SelectedItem = item;
                return;
            }
        }

        FormatSelector.SelectedIndex = 0;
    }
}
