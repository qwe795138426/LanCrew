using Sts2LanCoop.Core;
namespace LanCrew;
public static partial class Plugin {
    static string Preflight(){
        var lines=new List<string>{"本机 "+Prop<string>("GameBuild","Version")+" · LAN Crew "+Version};
        if(!Active)return "尚未连接房间";
        var peers=watched?.NetHost?.ConnectedPeerIds.ToArray()??new ulong[]{1};
        var entry=Prop<RunEntry?>("LanSession","ResumeEntry");
        if(watched!=null){
            lines.Add(Sts2LanCoop.Mod.HostDiagnostics.Tunnel());
            lines.Add($"收包预算触发 {Sts2LanCoop.Mod.AdmissionTransport.BudgetHits} 次 · 异常 {Sts2LanCoop.Mod.AdmissionTransport.Rejected} 次");
            var ids=peers.Append(1UL).ToHashSet();
            if(entry==null)lines.Add($"新房间 · {ids.Count}/4 人"+(ids.Count<2?" · 等待队友":""));
            else {
                lines.Add($"续局 · {ids.Count}/{entry.PlayerCount} 人 · "+(ids.SetEquals(entry.Slots.Select(s=>s.NativeId))?"角色到齐":"角色未到齐"));
                try {Call("RunStorage","ValidateEnvironment",entry);Catalog.ReadPayload(entry);lines.Add("存档摘要及本机模组环境已核对");}
                catch(Exception ex){lines.Add("存档检查失败："+UiError.ForUser(ex,"请返回存档管理核对后重试；详情已写入日志。",detail=>UiError.Log("开局检查存档失败",detail)));}
            }
            if(peers.Length>0)lines.Add((string?)Call("AdmissionTransport","ReloadBlockReason",ids)??"队友支持快速 SL 协议");
        }else lines.Add("客机 · 人数及存档由房主核对");
        if(Sts2LanCoop.Mod.QuickReload.TransferStatus is {Length:>0} transfer)lines.Add(transfer);
        var samples=traffic.Live(System.Environment.TickCount64);
        foreach(var id in peers)lines.Add(Clean(Name(id))+" · "+(samples.FirstOrDefault(p=>p.Key==id).Value.Text??"等待网络采样"));
        var session=Prop<string>("AdmissionTransport","Session");
        lines.Add(watched==null && FreshCheck(session,System.Environment.TickCount64)?comparison:
            watched!=null?"房主未获取队友清单":"当前无有效查房预览，入房时另行核验模组");
        return string.Join("\n",lines);
    }
}