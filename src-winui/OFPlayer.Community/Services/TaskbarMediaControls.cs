using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using OFPlayer_WinUI.ViewModels;

namespace OFPlayer_WinUI.Services;

internal sealed class TaskbarMediaControls : IDisposable
{
    private const uint WmActivate = 0x0006;
    private const uint WmShowWindow = 0x0018;
    private const uint WmSettingChange = 0x001A;
    private const uint WmNcDestroy = 0x0082;
    private const uint WmCommand = 0x0111;
    private const uint WmDpiChanged = 0x02E0;
    private const uint ThumbClicked = 0x1800;
    private const uint MsgFltAllow = 1;
    private const int SmCxSmIcon = 49;
    private const uint PreviousId = 1001, PlayPauseId = 1002, NextId = 1003;
    private const uint ButtonMask = 0x02 | 0x04 | 0x08; // Icon, tooltip, flags
    private const uint Disabled = 0x01;
    private static readonly Guid TaskbarClass = new("56FDF344-FD6D-11d0-958A-006097C9A090");

    private readonly nint hwnd;
    private readonly DispatcherQueue dispatcher;
    private readonly MainViewModel model;
    private readonly SubclassProc subclass;
    private readonly string baseTitle;
    private readonly TaskbarCoverPreview coverPreview;
    private readonly nint[] icons = new nint[4];
    private uint taskbarCreated;
    private bool attached;
    private bool buttonsAdded;
    private bool disposed;
    private bool lightTaskbar;
    private int iconSize;
    private ITaskbarList3? taskbar;
    private ButtonState? published;
    private string? appliedWindowTitle;

    private readonly record struct ButtonState(
        bool Playing, bool CanPlay, bool CanSkip, string? TrackTitle, string? TrackArtist,
        string Language, bool LightTaskbar, int IconSize);

    private enum Glyph { Previous, Play, Pause, Next }

    public TaskbarMediaControls(nint hwnd, DispatcherQueue dispatcher, MainViewModel model)
    {
        this.hwnd = hwnd;
        this.dispatcher = dispatcher;
        this.model = model;
        baseTitle = ReadWindowTitle(hwnd);
        coverPreview = new(hwnd, dispatcher);
        subclass = WindowSubclass;
        try
        {
            taskbarCreated = RegisterWindowMessage("TaskbarButtonCreated");
            if (taskbarCreated == 0 || !SetWindowSubclass(hwnd, subclass, 1, 0))
                throw new Win32Exception();
            attached = true;
            ChangeWindowMessageFilterEx(hwnd, taskbarCreated, MsgFltAllow, 0);
            ChangeWindowMessageFilterEx(hwnd, TaskbarCoverPreview.WmDwmSendIconicThumbnail, MsgFltAllow, 0);
            ChangeWindowMessageFilterEx(hwnd, TaskbarCoverPreview.WmDwmSendIconicLivePreviewBitmap, MsgFltAllow, 0);
            RebuildIcons(ReadLightTaskbarTheme(), ReadIconSize(hwnd));
            model.PropertyChanged += PlaybackChanged;
            Localization.LanguageChanged += DispatchUpdate;
            if (IsWindowVisible(hwnd)) Initialize();
            else
            {
                SyncWindowTitle(ReadState());
                SyncCoverArtwork();
            }
        }
        catch (Exception error)
        {
            LogFailure(error);
            Dispose();
        }
    }

    private nint WindowSubclass(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        try
        {
            if (message == WmNcDestroy) Dispose();
            else if (!disposed && message == taskbarCreated)
            {
                buttonsAdded = false;
                dispatcher.TryEnqueue(Initialize);
            }
            else if (!disposed && message == WmShowWindow && wParam == 0)
            {
                buttonsAdded = false;
            }
            else if (!disposed && !buttonsAdded &&
                ((message == WmShowWindow && wParam != 0) || (message == WmActivate && (wParam & 0xFFFF) != 0)))
            {
                dispatcher.TryEnqueue(Initialize);
            }
            else if (!disposed && (message == WmSettingChange || message == WmDpiChanged))
            {
                dispatcher.TryEnqueue(RefreshThemeOrDpi);
            }
            else if (!disposed && message == TaskbarCoverPreview.WmDwmSendIconicThumbnail)
            {
                if (coverPreview.HandleThumbnailRequest(lParam)) return 0;
            }
            else if (!disposed && message == TaskbarCoverPreview.WmDwmSendIconicLivePreviewBitmap)
            {
                if (coverPreview.HandleLivePreviewRequest()) return 0;
            }
            else if (!disposed && message == WmCommand && ((wParam >> 16) & 0xFFFF) == ThumbClicked)
            {
                var button = (uint)(wParam & 0xFFFF);
                if (button is PreviousId or PlayPauseId or NextId)
                {
                    PreviewLog.Write($"taskbar media: click id={button}");
                    dispatcher.TryEnqueue(() => _ = RunCommandAsync(button));
                    return 0;
                }
            }
        }
        catch (Exception error) { LogFailure(error); }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private async Task RunCommandAsync(uint button)
    {
        if (disposed) return;
        try
        {
            switch (button)
            {
                case PreviousId when model.CanSkip: await model.PlayPreviousAsync(); break;
                case PlayPauseId when model.CanPlay: await model.TogglePlaybackAsync(); break;
                case NextId when model.CanSkip: await model.PlayNextAsync(); break;
            }
        }
        catch (Exception error) { LogFailure(error); }
    }

    private void RefreshThemeOrDpi()
    {
        if (disposed) return;
        var nextLight = ReadLightTaskbarTheme();
        var nextSize = ReadIconSize(hwnd);
        if (nextLight == lightTaskbar && nextSize == iconSize) return;
        try
        {
            RebuildIcons(nextLight, nextSize);
            published = null;
            Update();
        }
        catch (Exception error) { LogFailure(error); }
    }

    private void Initialize()
    {
        if (disposed || !IsWindowVisible(hwnd)) return;
        try
        {
            ReleaseTaskbar();
            var type = Type.GetTypeFromCLSID(TaskbarClass, throwOnError: true)!;
            taskbar = (ITaskbarList3)Activator.CreateInstance(type)!;
            Marshal.ThrowExceptionForHR(taskbar.HrInit());
            var state = ReadState();
            var buttons = BuildButtons(state);
            // ThumbBarAddButtons succeeds once per Explorer taskbar tab lifecycle; fall back to update on re-entry.
            var addHr = taskbar.ThumbBarAddButtons(hwnd, (uint)buttons.Length, buttons);
            if (addHr < 0)
                Marshal.ThrowExceptionForHR(taskbar.ThumbBarUpdateButtons(hwnd, (uint)buttons.Length, buttons));
            buttonsAdded = true;
            ApplyTrackMetadata(state);
            SyncCoverArtwork();
            coverPreview.ReapplyIfReady();
            published = state;
            PreviewLog.Write($"taskbar media: initialized (addHr=0x{addHr:X8}, iconSize={iconSize}, lightTaskbar={lightTaskbar})");
        }
        catch (Exception error)
        {
            LogFailure(error);
            ReleaseTaskbar();
        }
    }

    private void PlaybackChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainViewModel.IsPlaying) or nameof(MainViewModel.CanPlay)
            or nameof(MainViewModel.CanSkip) or nameof(MainViewModel.IsConnected)
            or nameof(MainViewModel.Playback) or nameof(MainViewModel.PlaybackTitle)
            or nameof(MainViewModel.PlaybackArtist) or nameof(MainViewModel.PlaybackArtwork)
            or nameof(MainViewModel.CurrentTrackDetail))
            DispatchUpdate();
    }

    private void DispatchUpdate()
    {
        if (disposed) return;
        if (dispatcher.HasThreadAccess) Update();
        else dispatcher.TryEnqueue(Update);
    }

    private ButtonState ReadState()
    {
        var active = model.IsConnected && model.Playback.ActiveTrackId is not null;
        var title = active && !string.IsNullOrWhiteSpace(model.PlaybackTitle) ? model.PlaybackTitle.Trim() : null;
        var artist = active && !string.IsNullOrWhiteSpace(model.PlaybackArtist) ? model.PlaybackArtist.Trim() : null;
        return new(model.IsPlaying, model.CanPlay, model.CanSkip, title, artist, Localization.Resolved, lightTaskbar, iconSize);
    }

    private static string? FormatTrackSummary(ButtonState state) =>
        string.IsNullOrWhiteSpace(state.TrackTitle) ? null
        : string.IsNullOrWhiteSpace(state.TrackArtist) ? state.TrackTitle
        : $"{state.TrackTitle} — {state.TrackArtist}";

    private void Update()
    {
        if (disposed) return;
        var state = ReadState();
        SyncWindowTitle(state);
        SyncCoverArtwork();
        if (taskbar is null)
        {
            if (!buttonsAdded && IsWindowVisible(hwnd)) Initialize();
            return;
        }
        if (published == state) return;
        try
        {
            var buttons = BuildButtons(state);
            Marshal.ThrowExceptionForHR(taskbar.ThumbBarUpdateButtons(hwnd, (uint)buttons.Length, buttons));
            ApplyTrackMetadata(state);
            published = state;
        }
        catch (Exception error)
        {
            LogFailure(error);
            ReleaseTaskbar();
        }
    }

    private void SyncCoverArtwork()
    {
        var active = model.IsConnected && model.Playback.ActiveTrackId is not null;
        coverPreview.SetArtwork(active ? model.PlaybackArtwork : null);
    }

    private void ApplyTrackMetadata(ButtonState state)
    {
        SyncWindowTitle(state);
        if (taskbar is null) return;
        var tip = Truncate(FormatTrackSummary(state) ?? baseTitle, 259);
        taskbar.SetThumbnailTooltip(hwnd, tip);
    }

    private void SyncWindowTitle(ButtonState state)
    {
        var summary = FormatTrackSummary(state);
        var nextTitle = summary is null ? baseTitle : $"{summary} · {baseTitle}";
        if (appliedWindowTitle == nextTitle) return;
        appliedWindowTitle = nextTitle;
        SetWindowText(hwnd, nextTitle);
    }

    private ThumbButton[] BuildButtons(ButtonState state)
    {
        var summary = FormatTrackSummary(state);
        var playAction = state.Playing ? "pause" : "play";
        var playTip = Localization.GetCommunity("taskbar.media." + playAction);
        if (summary is not null) playTip = $"{playTip} · {summary}";
        return
        [
            Button(PreviousId, Glyph.Previous, Localization.GetCommunity("taskbar.media.previous"), state.CanSkip),
            Button(PlayPauseId, state.Playing ? Glyph.Pause : Glyph.Play, playTip, state.CanPlay),
            Button(NextId, Glyph.Next, Localization.GetCommunity("taskbar.media.next"), state.CanSkip),
        ];
    }

    private ThumbButton Button(uint id, Glyph glyph, string tip, bool enabled) => new()
    {
        Mask = ButtonMask,
        Id = id,
        Icon = icons[(int)glyph],
        Tip = Truncate(tip, 259),
        Flags = enabled ? 0 : Disabled,
    };

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private void RebuildIcons(bool light, int size)
    {
        var next = new nint[icons.Length];
        try
        {
            for (var i = 0; i < next.Length; i++) next[i] = CreateGlyph((Glyph)i, light, size);
        }
        catch
        {
            foreach (var handle in next) if (handle != 0) DestroyIcon(handle);
            throw;
        }
        for (var i = 0; i < icons.Length; i++)
        {
            if (icons[i] != 0) DestroyIcon(icons[i]);
            icons[i] = next[i];
        }
        lightTaskbar = light;
        iconSize = size;
    }

    private static nint CreateGlyph(Glyph glyph, bool lightBackground, int size)
    {
        var header = new BitmapInfoHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            Width = size,
            Height = -size,
            Planes = 1,
            BitCount = 32,
        };
        var color = CreateDIBSection(0, ref header, 0, out var bits, 0, 0);
        if (color == 0) throw new Win32Exception();
        nint mask = 0;
        try
        {
            var pixels = Rasterize(glyph, lightBackground ? 28 : 255, size);
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            // The alpha channel supplies transparency. Monochrome AND masks are WORD-aligned per scanline.
            var maskStride = ((size + 15) / 16) * 2;
            mask = CreateBitmap(size, size, 1, 1, new byte[maskStride * size]);
            if (mask == 0) throw new Win32Exception();
            var info = new IconInfo { IsIcon = true, Color = color, Mask = mask };
            var icon = CreateIconIndirect(ref info);
            return icon != 0 ? icon : throw new Win32Exception();
        }
        finally
        {
            if (mask != 0) DeleteObject(mask);
            DeleteObject(color);
        }
    }

    private static int[] Rasterize(Glyph glyph, int ink, int size)
    {
        var pixels = new int[size * size];
        var scale = 24.0 / size;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var coverage = 0;
                for (var sample = 0; sample < 16; sample++)
                {
                    var px = (x + (sample % 4 + 0.5) / 4) * scale;
                    var py = (y + (sample / 4 + 0.5) / 4) * scale;
                    if (InsideGlyph(glyph, px, py)) coverage++;
                }
                var alpha = (uint)(coverage * 255 / 16);
                var channel = (uint)(ink * alpha / 255);
                pixels[y * size + x] = unchecked((int)((alpha << 24) | (channel << 16) | (channel << 8) | channel));
            }
        }
        return pixels;
    }

    private static bool InsideGlyph(Glyph glyph, double x, double y)
    {
        if (y < 4.5 || y >= 19.5) return false;
        var mid = Math.Abs(y - 12.0);
        return glyph switch
        {
            Glyph.Previous => (x >= 4.0 && x < 6.8) || (x >= 8.2 + mid * 1.48 && x < 19.5),
            Glyph.Next => (x >= 17.2 && x < 20.0) || (x >= 4.5 && x < 15.8 - mid * 1.48),
            Glyph.Play => x >= 6.5 && x < 19.8 - mid * 1.75,
            Glyph.Pause => (x >= 5.8 && x < 9.8) || (x >= 14.2 && x < 18.2),
            _ => false,
        };
    }

    private static bool ReadLightTaskbarTheme()
    {
        const nuint HkeyCurrentUser = 0x80000001;
        const uint RrfRtRegDword = 0x00000010;
        var size = sizeof(uint);
        var hr = RegGetValue(HkeyCurrentUser,
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", RrfRtRegDword, out _, out var value, ref size);
        return hr == 0 && value != 0;
    }

    private static int ReadIconSize(nint window)
    {
        var dpi = GetDpiForWindow(window);
        var metric = dpi > 0 ? GetSystemMetricsForDpi(SmCxSmIcon, dpi) : GetSystemMetrics(SmCxSmIcon);
        return Math.Clamp(metric > 0 ? metric : 24, 16, 48);
    }

    private static string ReadWindowTitle(nint window)
    {
        var length = GetWindowTextLength(window);
        if (length <= 0) return "OFPlayer Community";
        var buffer = new char[length + 1];
        var copied = GetWindowText(window, buffer, buffer.Length);
        return copied > 0 ? new string(buffer, 0, copied) : "OFPlayer Community";
    }

    private static void LogFailure(Exception error) => PreviewLog.Write($"taskbar media: {error.GetType().Name} (0x{error.HResult:X8})");

    private void ReleaseTaskbar()
    {
        var instance = taskbar;
        taskbar = null;
        published = null;
        if (instance is null) return;
        try { Marshal.ReleaseComObject(instance); }
        catch (Exception error) { LogFailure(error); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        model.PropertyChanged -= PlaybackChanged;
        Localization.LanguageChanged -= DispatchUpdate;
        coverPreview.Dispose();
        try { if (attached) RemoveWindowSubclass(hwnd, subclass, 1); }
        catch (Exception error) { LogFailure(error); }
        ReleaseTaskbar();
        foreach (var icon in icons)
        {
            try { if (icon != 0) DestroyIcon(icon); }
            catch (Exception error) { LogFailure(error); }
        }
    }

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(nint window);
        [PreserveSig] int DeleteTab(nint window);
        [PreserveSig] int ActivateTab(nint window);
        [PreserveSig] int SetActiveAlt(nint window);
        [PreserveSig] int MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        [PreserveSig] int SetProgressValue(nint window, ulong completed, ulong total);
        [PreserveSig] int SetProgressState(nint window, uint flags);
        [PreserveSig] int RegisterTab(nint tab, nint window);
        [PreserveSig] int UnregisterTab(nint tab);
        [PreserveSig] int SetTabOrder(nint tab, nint before);
        [PreserveSig] int SetTabActive(nint tab, nint window, uint reserved);
        [PreserveSig] int ThumbBarAddButtons(nint window, uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] ThumbButton[] buttons);
        [PreserveSig] int ThumbBarUpdateButtons(nint window, uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] ThumbButton[] buttons);
        [PreserveSig] int ThumbBarSetImageList(nint window, nint imageList);
        [PreserveSig] int SetOverlayIcon(nint window, nint icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
        [PreserveSig] int SetThumbnailTooltip(nint window, [MarshalAs(UnmanagedType.LPWStr)] string? tip);
        [PreserveSig] int SetThumbnailClip(nint window, nint rect);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    private struct ThumbButton
    {
        public uint Mask, Id, Bitmap;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Tip;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool IsIcon;
        public uint XHotspot, YHotspot;
        public nint Mask, Color;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(nint hwnd, uint message, uint action, nint changeFilterStruct);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowText(nint hwnd, string text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hwnd, [Out] char[] buffer, int maxCount);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegGetValue(nuint hKey, string subKey, string valueName, uint flags,
        out uint type, out uint data, ref int dataSize);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateBitmap(int width, int height, uint planes, uint bitCount, byte[] bits);
    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint handle);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconIndirect(ref IconInfo info);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);
}
