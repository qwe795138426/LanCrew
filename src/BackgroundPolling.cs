using Sts2LanCoop.Mod;

namespace LanCrew;

public static partial class Plugin
{
    // Process-local switch, also available in the host lobby. No preference file
    // is read/written; LANCREW_BACKGROUND_POLL=off disables it before first host.
    public static bool BackgroundPollingEnabled
    {
        get=>OwnerTransportLoop.Enabled;
        set=>OwnerTransportLoop.SetEnabled(value);
    }
}
