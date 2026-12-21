namespace OFPlayer_WinUI.Services;

/// <summary>
/// How a session is routed, which mode the Hub runs in and the raw reason behind a
/// failure are engineering details. Product surfaces leave them out and describe what
/// the listener can do instead. A development launch opts back in with
/// OFPLAYER_WINUI_ENGINEERING_DETAILS=1 (scripts/run-winui.ps1 -EngineeringDetails).
/// </summary>
public static class EngineeringDetails
{
    public static bool Visible { get; } = Environment.GetEnvironmentVariable("OFPLAYER_WINUI_ENGINEERING_DETAILS") == "1";

    // Test builds expose the connection choice without enabling unrelated diagnostics.
    public static bool TransportControlsVisible
    {
        get
        {
#if DEBUG || OFPLAYER_DEV
            return true;
#else
            return Visible;
#endif
        }
    }
}
