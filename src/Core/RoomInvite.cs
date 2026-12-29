namespace Sts2LanCoop.Core;

public static class RoomInvite
{
    private const string Prefix = "杀戮尖塔 2 · LAN ";
    public static string Format(Endpoint endpoint, string game) =>
        $"{endpoint}\n{Prefix}Crew {LanCrew.Plugin.Version} · 游戏 {game} · 加入房间时粘贴邀请";
    public static Endpoint? Parse(string? input)
    {
        if (input is null or { Length: > 512 }) return null;
        var lines = input.Trim().Split('\n');
        if (lines.Length > 2 || lines.Length == 2 && !lines[1].StartsWith(Prefix,StringComparison.Ordinal)) return null;
        return Endpoint.TryParse(lines[0], out var address, out _) ? address : null;
    }
}
