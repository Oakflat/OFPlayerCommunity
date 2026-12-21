using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Input;
using Windows.System;
using Windows.UI.Core;

namespace OFPlayer.Community;

public sealed partial class MainWindow
{
    private void InitializeShortcuts() => ShellRoot.PreviewKeyDown += OnShellPreviewKeyDown;

    private void OnShellPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || shellPage is ShellPage.Video or ShellPage.Opened || immersiveActive || !model.IsConnected || ShellRoot.XamlRoot is not { } root)
            return;
        if (IsDown(VirtualKey.Menu)) return;
        var somethingOpen = VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is not ToolTip);
        var focus = ClassifyFocus(FocusManager.GetFocusedElement(root) as DependencyObject);
        var ctrl = IsDown(VirtualKey.Control);
        switch (args.Key)
        {
            case VirtualKey.Space when !ctrl && !IsDown(VirtualKey.Shift) && ShortcutPolicy.SpaceTogglesPlayback(focus, model.IsMultiSelect, somethingOpen):
                args.Handled = true;
                _ = model.TogglePlaybackAsync();
                break;
            case VirtualKey.F when ctrl && ShortcutPolicy.CtrlFSearches(somethingOpen) && LibraryPage.TryFocusSearch():
                args.Handled = true;
                break;
            case VirtualKey.Left when ctrl && ShortcutPolicy.CtrlArrowSkips(focus, somethingOpen):
                args.Handled = true;
                _ = model.PlayPreviousAsync();
                break;
            case VirtualKey.Right when ctrl && ShortcutPolicy.CtrlArrowSkips(focus, somethingOpen):
                args.Handled = true;
                _ = model.PlayNextAsync();
                break;
        }
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private static readonly HashSet<string> SongLists = new(StringComparer.Ordinal) { "Tracks", "RemoteList", "Songs" };

    private static FocusKind ClassifyFocus(DependencyObject? focused)
    {
        if (focused is null) return FocusKind.Nothing;
        if (focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or ComboBox or NumberBox) return FocusKind.TextEntry;
        if (focused is ListViewItem or GridViewItem)
        {
            for (var parent = VisualTreeHelper.GetParent(focused); parent is not null; parent = VisualTreeHelper.GetParent(parent))
                if (parent is ListViewBase list) return SongLists.Contains(list.Name) ? FocusKind.SongRow : FocusKind.Activator;
            return FocusKind.Activator;
        }
        return focused is Control { IsTabStop: true } ? FocusKind.Activator : FocusKind.Other;
    }
}
