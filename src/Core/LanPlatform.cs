namespace Sts2LanCoop.Core;

public enum LanPlatformKind { Windows, Android, Unsupported, Linux }

public static class LanPlatform
{
    public static LanPlatformKind Parse(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "windows" => LanPlatformKind.Windows,
        "linux" or "linuxbsd" => LanPlatformKind.Linux,
        "android" => LanPlatformKind.Android,
        _ => LanPlatformKind.Unsupported
    };
    public static bool CanJoin(LanPlatformKind kind) => kind is LanPlatformKind.Windows or LanPlatformKind.Linux or LanPlatformKind.Android;
    public static bool CanHost(LanPlatformKind kind) => CanJoin(kind);
    public static bool CanSyncMods(LanPlatformKind kind) => kind == LanPlatformKind.Windows;
    public static bool CanQuickReload(LanPlatformKind kind) => CanHost(kind);
    public static bool CanShareUnlocks(LanPlatformKind kind) => kind == LanPlatformKind.Windows;
}
