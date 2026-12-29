using MegaCrit.Sts2.Core.Entities.Multiplayer;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Only fixed local vocabulary crosses the admission network boundary; never retain a remote exception/inner exception.
internal sealed class AdmissionRequestException(bool rejected):IOException(rejected
    ? "入房请求被拒绝：请刷新大厅，与房主核对空闲角色、身份及版本后手动重试；远端原因未经核实。"
    : "房间响应格式或版本不匹配：请双方统一游戏与模组版本，刷新大厅后手动重试。") { }

internal static class NetworkDiagnosis
{
    internal static AdmissionMessage ReadAdmission(byte[] packet)
    {
        AdmissionMessage response;
        try {response=AdmissionWire.Decode(packet);}
        catch(Exception error) when(error is InvalidDataException or System.Text.Json.JsonException){throw new AdmissionRequestException(false);}
        if(response.Operation!="info")throw new AdmissionRequestException(false);
        if(response.Error.Length>0)throw new AdmissionRequestException(true);
        return response;
    }
    internal static void ReportAdmissionFailure(AdmissionRequestException error,Action<string> show)
    {
        Advisory(()=>show(error.Message));
        Advisory(()=>Console.WriteLine("[LanCrew Net] "+error.Message));
    }
    // Advisory failures must not interrupt native disconnect, cleanup or the manual-return offer.
    // Never log the diagnostic exception: it may contain endpoint/debug text too.
    internal static void Advisory(Action diagnose){try{diagnose();}catch{}}
    internal static void ReportJoinFailure(NetErrorInfo error,Action<string> show)
    {
        string text="连接失败：诊断暂不可用；请核对双方游戏、模组版本及 UDP 配置后手动重试。";
        Advisory(()=>text="连接失败："+Describe(error));
        Advisory(()=>show(text));
        Advisory(()=>Console.WriteLine("[LanCrew Net] "+text));
    }
    // Native cause has priority over samples. Never include GetErrorString/ToString/debug fields.
    internal static string Describe(NetErrorInfo error,NetworkView? sample=null)
    {
        var reason=error.GetReason();
        string text=reason switch {
            NetError.StateDivergence=>"状态失步：停止操作，从可信保存点重新组队。不是网络质量结论。",
            NetError.VersionMismatch or NetError.ModMismatch or NetError.InvalidHandshake or NetError.InvalidJoin or NetError.SecureConnectionFailed=>
                "握手或版本校验失败：核对游戏、模组和入房条件；不要绕过校验。",
            NetError.Kicked=>"已被移出房间：请与房主确认，不自动重连。",
            NetError.HostAbandoned=>"房主已放弃对局：这不是网络中断。",
            NetError.QuitGameOver=>"对局已结束并离房：这不是网络中断。",
            _ when error.SelfInitiated=>"本机主动结束连接：这不是网络恢复信号。",
            NetError.Quit=>"对端正常离房：如需继续，请与房主确认大厅已开放。",
            NetError.NoInternet=>"原生报告网络不可用：检查本机网络连接后手动重试。",
            NetError.Timeout or NetError.HandshakeTimeout or NetError.LobbyJoinTimeout=>"原生连接超时：核对双方仍在线及 UDP 配置，等大厅开放后手动重试。",
            NetError.UnknownNetworkError=>"原生网络异常：原因尚不明确；核对双方连接后手动重试。",
            NetError.CancelledJoin=>"加入已取消：需要时从加入页重新操作。",
            NetError.LobbyFull or NetError.RunInProgress or NetError.NotInSaveGame or NetError.JoinBlockedByUser=>"入房条件不满足：请刷新大厅并与房主确认空闲角色及权限。",
            _=>"连接已结束，原因未确定：先核对原生提示，再查看本机诊断。"
        };
        if(!error.SelfInitiated && reason is NetError.Timeout or NetError.NoInternet or NetError.UnknownNetworkError)
            text+=" "+(sample is {} view?"断开前："+view.Title+"；样本仅供参考。":"断开前无有效网络样本。")+"不能据此定位 FRP 或某一段链路。";
        return text;
    }
}
