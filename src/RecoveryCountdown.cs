using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using Sts2LanCoop.Mod;

namespace LanCrew;
public static partial class Plugin
{
    // Consent is scoped to this host connection only, never inherited by the next room.
    static bool autoRebuild;
    static Interruption? interruption;
    // Keep the episode roster even after the one-shot countdown is invalidated.
    static readonly HashSet<ulong> departures=[];
    static bool disconnected=>departures.Count!=0;
    static Interruption? TrackLoss(ulong id){
        bool ongoing=disconnected;
        departures.Add(id);
        if(ongoing){
            pendingPrompt=interruption=null;
            return null;
        }
        return interruption=new Interruption(connection,session,AdmissionTransport.Session,QuickReload.Epoch,id,autoRebuild);
    }
    internal sealed record Interruption(long Connection,long Session,string Room,ulong Epoch,ulong Missing,bool Automatic)
    {
        internal bool Current(long connection,long session,string room,ulong epoch,bool online)=>
            !online && Missing>1 && Connection==connection && Session==session && Room==room && Epoch==epoch;
    }
    static bool StillMissing(Interruption? lost)=>lost!=null && ReferenceEquals(lost,interruption) && disconnected && Active &&
        watched!=null && ReferenceEquals(watched,LanSession.HostedService) && LanSession.HostedService?.NetHost is {} host &&
        lost.Current(connection,session,AdmissionTransport.Session,QuickReload.Epoch,host.ConnectedPeerIds.Contains(lost.Missing));

    static void CheckReturn(){
        if(!disconnected || watched==null || !ReferenceEquals(watched,LanSession.HostedService) ||
            LanSession.HostedService?.NetHost is not {} host || !departures.IsSubsetOf(host.ConnectedPeerIds))return;
        departures.Clear();
        pendingPrompt=interruption=null;
        Report("队友已重新连接，已停止重建");
    }

    internal sealed class Countdown
    {
        readonly long start;
        long last;
        internal Countdown(long now)=>start=last=now;
        internal int Seconds {get;private set;}=10;
        internal bool Approved {get;private set;}
        bool finished;
        internal bool Advance(long now,bool current){
            if(finished)return false;
            // A suspended/background window or stalled frame must never skip the cancel opportunity.
            if(!current || now<last || now-last>1000){finished=true;return false;}
            last=now;
            Seconds=(int)Math.Max(0,(start+10000-now+999)/1000);
            if(Seconds>0)return true;
            finished=Approved=true;return false;
        }
    }
    static async Task<bool> CountDown(NGame game,string text,Func<bool> current){
        if(NativeUi.Top!=null || hud?.Visible!=true || !current())return false;
        var tree=game.GetTree();var page=new NativePage{Name="CrewRecovery",Heading="队友掉线 · 即将自动重建",Dialog=true};
        bool canceled=false;
        try{
            tree.Root.AddChild(page);
            NativeUi.Label(page.Body,text,26);
            var label=NativeUi.Label(page.Body,"",30,true);
            void Cancel()=>canceled=true;
            page.CloseRequested=Cancel;page.TreeExiting+=Cancel;
            var cancel=new UiAction(page.Footer,"取消自动重建（Esc）",Cancel);
            NativeUi.FocusLoop(page);cancel.Node.GrabFocus();
            var clock=new Countdown(System.Environment.TickCount64);
            while(clock.Advance(System.Environment.TickCount64,!canceled && NativeUi.Top==page && tree.Root.HasFocus() &&
                NModalContainer.Instance?.OpenModal==null && current())){
                label.Text=$"{clock.Seconds} 秒后退出本局，回到上方保存点";
                await game.ToSignal(tree,SceneTree.SignalName.ProcessFrame);
            }
            return clock.Approved;
        }finally{if(GodotObject.IsInstanceValid(page)&&!page.IsQueuedForDeletion())page.QueueFree();}
    }
}
