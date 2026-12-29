using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

namespace LanCrew;

internal sealed class PartyWait
{
    // Only set on the game transport after admission, not discovery, mod sync or new handshakes.
    internal static void Extend(ENetPacketPeer? peer)
    {
        try{
            if(peer!=null && GodotObject.IsInstanceValid(peer) && peer.GetState()==ENetPacketPeer.PeerState.Connected)
                peer.SetTimeout(32,LinkWait.TimeoutMs,LinkWait.TimeoutMs);
        }catch(Exception ex){Console.WriteLine("[LanCrew] ENet timeout unchanged: "+ex.GetType().Name);}
    }
    internal static void Client(NetClientGameService service)
    {
        if(service.NetClient is ENetClient client)
            Extend(AccessTools.Field(typeof(ENetClient),"_peer")?.GetValue(client) as ENetPacketPeer);
    }

    private readonly Dictionary<ulong,(ConnectionStats Source,LinkWait Wait)> states=[];
    private readonly CanvasLayer parent;
    private ColorRect? mask;
    private Label? title,note;
    private ulong shown;
    private object? observedService;
    private ulong? previousTick;
    private ulong since;
    private bool folded;
    internal PartyWait(CanvasLayer parent)=>this.parent=parent;

    internal void Detach(){
        if(shown==0)return;
        shown=0;
        GD.Print("[LanCrew] Team wait ended reason=hud-detached");
    }
    internal void Tick(bool playing)
    {
        ulong now=Time.GetTicksMsec(), waiting=0;
        bool stalled=previousTick is {} before && now-before>=1500;
        previousTick=now;
        var host=LanSession.HostedService;
        var service=ChatWire.Service;
        if(!ReferenceEquals(service,observedService)){
            if(shown!=0)GD.Print("[LanCrew] Team wait ended reason=service-change");
            observedService=service;states.Clear();shown=0;folded=false;stalled=false;
        }
        var reason=WaitReason.Team;
        ulong silence=0;
        bool monitoring=playing && service?.IsConnected==true && !QuickReload.Busy;
        if(monitoring && service!=null){
            void Poll(ulong id){
                bool known=states.TryGetValue(id,out var state);
                if(service.GetStatsForPeer(id) is not {} stats){
                    // No statistics during a tunnel interruption must not become a
                    // false clear. Only retain peers still on the native roster.
                    if(known && state.Wait.Step(now,null,service.IsGameLoading,double.NaN,stalled) && (waiting==0 || id<waiting)){
                        waiting=id;reason=state.Wait.Reason;silence=state.Wait.SilenceMs;
                    }
                    return;
                }
                if(!known || !ReferenceEquals(state.Source,stats))
                    states[id]=state=(stats,known?state.Wait.Replacement():new LinkWait());
                if(state.Wait.Step(now,stats.LastReceivedTime,stats.RemoteIsLoading || service.IsGameLoading,stats.PacketLoss,stalled,stats.PingMsec) && (waiting==0 || id<waiting)){
                    waiting=id;reason=state.Wait.Reason;silence=state.Wait.SilenceMs;
                }
            }
            if(host?.NetHost is {} net){
                var online=net.ConnectedPeerIds.ToArray();
                foreach(var id in online)Poll(id);
                foreach(var id in states.Keys)if(Array.IndexOf(online,id)<0)states.Remove(id);
            }else if(host==null){
                Poll(1);
                if(waiting==0)waiting=AdmissionTransport.TeamWait(now);
            }
        }else states.Clear();
        if(host!=null)AdmissionTransport.PublishWait(waiting,now);
        if(shown!=waiting){
            if(shown!=0 && waiting!=0)GD.Print("[LanCrew] Team wait ended reason=peer-switch");
            shown=waiting;since=now;folded=false;
            if(waiting!=0)GD.Print($"[LanCrew] Team wait started reason={reason} silenceMs={silence}");
            else GD.Print(monitoring?"[LanCrew] Team wait cleared":"[LanCrew] Team wait ended reason=monitor-inactive");
        }
        if(waiting==0 || folded){if(mask?.Visible==true)mask.Visible=false;return;}
        if(mask==null)Build();
        var name=waiting==1?"房主":AdmissionTransport.Name(waiting)??"队友";
        name=string.Concat(name.EnumerateRunes().Where(c=>!System.Text.Rune.IsControl(c)).Take(24));
        var text=$"{name}  ·  已等待 {(now-since)/1000} 秒";
        if(title!.Text!=text){title.Text=text;FrameWork.UiWrite(text:true);}
        string hint=reason switch {
            WaitReason.Loading=>"场景载入中，正在等待回应。",
            WaitReason.Silence=>$"已 {silence/1000} 秒未收到心跳，请勿重复操作。",
            WaitReason.Loss=>"丢包估值偏高，正在等待连接稳定。",
            WaitReason.Checking=>"正在复核心跳，尚未确认同步。",
            _=>"房主正在等待其他队友回应。"
        };
        if(note!.Text!=hint){note.Text=hint;FrameWork.UiWrite(text:true);}
        if(!mask!.Visible)mask.Visible=true;
    }

    private void Build(){
        // Block accidental clicks only. The scene, heartbeats and native queues must keep running.
        mask=new ColorRect{Name="CrewTeamWait",Color=new Color("07151eb0"),MouseFilter=Control.MouseFilterEnum.Stop};
        parent.AddChild(mask);mask.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var plaque=new WaitPlaque(mask,"等待队友");
        title=NativeUi.Label(plaque.Body,"",24);title.HorizontalAlignment=HorizontalAlignment.Center;
        // Auto-height wrapped labels in a VBox collapse with ellipsis on Godot 4.5.
        title.MaxLinesVisible=2;
        note=NativeUi.Label(plaque.Body,"",20);
        note.HorizontalAlignment=HorizontalAlignment.Center;
        var dismiss=new Button{Text="收起提示 · 保持连接",SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};
        Plugin.Paint(dismiss,tone:"go",size:23);plaque.Footer.AddChild(dismiss);
        dismiss.Pressed+=()=>{folded=true;mask.Visible=false;};
    }
}
