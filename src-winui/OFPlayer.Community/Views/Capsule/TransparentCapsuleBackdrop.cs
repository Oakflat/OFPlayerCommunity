using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace OFPlayer_WinUI.Views.Capsule;

/// <summary>
/// Per-pixel transparent system backdrop for the native WinUI 3 lyric capsule window.
/// Clears WinUI's opaque theme backing plate with an alpha-0 Windows.UI.Composition brush
/// so the desktop shows cleanly around the rounded capsule shell.
/// </summary>
internal sealed class TransparentCapsuleBackdrop : SystemBackdrop
{
    private static object? dispatcherQueueController;
    private static Windows.UI.Composition.Compositor? systemCompositor;
    private readonly Dictionary<ICompositionSupportsSystemBackdrop, Windows.UI.Composition.CompositionColorBrush> brushes = new();

    private static Windows.UI.Composition.Compositor GetSystemCompositor()
    {
        if (systemCompositor is not null) return systemCompositor;
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is null && dispatcherQueueController is null)
        {
            var options = new DispatcherQueueOptions
            {
                Size = Marshal.SizeOf<DispatcherQueueOptions>(),
                ThreadType = 2, // DQTYPE_THREAD_CURRENT
                ApartmentType = 2, // DQTAT_COM_STA
            };
            Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, ref dispatcherQueueController));
        }

        systemCompositor = new Windows.UI.Composition.Compositor();
        return systemCompositor;
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        var brush = GetSystemCompositor().CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        connectedTarget.SystemBackdrop = brush;
        brushes[connectedTarget] = brush;
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        if (brushes.Remove(disconnectedTarget, out var brush))
        {
            disconnectedTarget.SystemBackdrop = null;
            brush.Dispose();
        }

        base.OnTargetDisconnected(disconnectedTarget);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int Size;
        public int ThreadType;
        public int ApartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(
        DispatcherQueueOptions options,
        [MarshalAs(UnmanagedType.IUnknown)] ref object? controller);
}
