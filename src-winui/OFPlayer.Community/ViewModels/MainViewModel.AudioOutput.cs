using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>
/// Inputs for Settings › Playback › Audio output. Every value is read from host state the
/// view model already keeps in revision order; nothing here polls or writes audio state.
/// </summary>
public sealed partial class MainViewModel
{
    private AudioPlaybackOrigin AudioOrigin => playback.ActiveTrackId switch
    {
        null => AudioPlaybackOrigin.None,
        "external" => AudioPlaybackOrigin.External,
        _ => AudioPlaybackOrigin.Local,
    };

    public AudioPathInput AudioPathInput
    {
        get
        {
            var origin = AudioOrigin;
            var detail = origin == AudioPlaybackOrigin.Local && CurrentTrackDetail is { } loaded && loaded.Id == playback.ActiveTrackId ? loaded : null;
            return new AudioPathInput(
                IsConnected,
                playback.SignalPath,
                origin,
                null,
                detail?.Format ?? string.Empty,
                detail?.SampleRate ?? 0,
                detail?.BitDepth ?? 0,
                audioEngineStatus?.ActiveEngine);
        }
    }

    public string? OutputPreferredDeviceId => outputDevices.PreferredDeviceId;
    public bool OutputPrefersSystemDefault => outputDevices.PrefersSystemDefault;
    public bool OutputPreferredDeviceAvailable => outputDevices.PreferredDeviceAvailable;
    public string? OutputActiveDeviceName => outputDevices.ActiveDeviceName;

    internal static string AudioText(string key, params (string Name, string Value)[] arguments) =>
        arguments.Length == 0 ? Localization.Get(key) : Localization.Format(key, arguments);
}
