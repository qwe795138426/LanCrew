namespace Sts2LanCoop.Core;

internal static class LobbyDiagnostics
{
    // Remote strings are evidence supplied by the peer, never trusted UI instructions.
    internal static string Field(string? value,int length=48)
    {
        if(string.IsNullOrWhiteSpace(value))return "未知";
        var text=new string(value.Take(length).Select(c=>char.IsLetterOrDigit(c)||c is '.' or '-' or '_' or '+' or '`' ? c : '?').ToArray());
        return value.Length>length?text+"…":text;
    }
    internal static string Game(string? host,string? local)=>
        $"游戏版本不同：房主 {Field(host)} / 本机 {Field(local)}。请先统一游戏构建，再检查模组。";

    internal static string Versions(SyncMod target,SyncMod? current)
    {
        string State(SyncMod? mod)=>mod==null?"未安装":Field(mod.Version)+(mod.Loaded?"":"（未启用）");
        var hash="";
        if(current!=null && target.Version==current.Version && target.Fingerprint!=current.Fingerprint)
            hash=$"；文件指纹 房主 {Field(target.Fingerprint,10)} / 本机 {Field(current.Fingerprint,10)}";
        return $"{Field(target.Id)}：房主 {Field(target.Version)} / 本机 {State(current)}{hash}";
    }
    internal static string MessageDiff(string[] guest,string[] host)
    {
        static string Side(string[] types)=>types.Length==0?"无":
            $"{types.Length} 项（{string.Join("、",types.Take(2).Select(t=>Field(t,72)))}{(types.Length>2?" 等":"")}）";
        static bool Quick(string name)=>name.StartsWith("QuickSlAndRerollStart.",StringComparison.OrdinalIgnoreCase);
        var tip=guest.Any(Quick)||host.Any(Quick)?
            $"{(guest.Any(Quick)?"加入方":"")}{(guest.Any(Quick)&&host.Any(Quick)?"和":"")}{(host.Any(Quick)?"房主":"")}存在 QuickSlAndRerollStart 独有消息。同行已内置快速 SL，请核查并停用额外快速 SL，重启游戏。":
            "请核对双方游戏构建、网络模组及依赖，统一版本并重启。";
        return $"原版消息类型不同：仅房主 {Side(host)}；仅加入方 {Side(guest)}。{tip}";
    }
}
