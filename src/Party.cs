using Godot;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Runs;
using STS2RitsuLib.Networking.Sidecar;
using System.Collections.Concurrent;
using System.Text;
namespace LanCrew;
public static partial class Plugin
{
    const ulong Op=0x4C434831;
    static volatile ConcurrentQueue<(ulong Id,string Text,bool Relay)> inbox=new();
    static readonly ConcurrentDictionary<ulong,(string Text,long At)> stats=new();
    static readonly Dictionary<ulong,long> sent=[];
    static CanvasLayer? hud;
    static bool chat;
    static string Name(ulong id)=>Prop<Dictionary<string,string>>("AdmissionTransport","Names").GetValueOrDefault(id.ToString())??(id==1?"房主":"队友");
    static void Sample(ConnectionStats __instance) {
        if(hud is null)return;
        stats[__instance.PeerId]=($"{__instance.PingMsec:0} ms   丢包 {__instance.PacketLoss:P1}",System.Environment.TickCount64);
    }
    static string Clean(string s)=>new string(s.Where(c=>!char.IsControl(c)&&char.GetUnicodeCategory(c)!=System.Globalization.UnicodeCategory.Format).Take(100).ToArray()).Trim();
    static void RegisterChat(){
        RitsuLibSidecarBus.RegisterHandler(Op,ctx=>{
            var queue=inbox;
            if(hud is null||ctx.Payload.Length is 0 or >420||queue.Count>=24||(!ctx.IsHostIngest&&ctx.SenderNetId!=1))return;
            var text=Clean(Encoding.UTF8.GetString(ctx.Payload.Span));
            if(text.Length>0)queue.Enqueue((ctx.SenderNetId,text,ctx.IsHostIngest));
        });chat=true;
    }
    static bool Send(string text,bool host) {
        var bytes=Encoding.UTF8.GetBytes(text);
        return host?RitsuLibSidecarHighLevelSend.TrySendAsHostBroadcast(RunManager.Instance,Op,bytes,RitsuLibSidecarDeliverySemantics.StableSync):RitsuLibSidecarHighLevelSend.TrySendAsClient(RunManager.Instance,Op,bytes,RitsuLibSidecarDeliverySemantics.StableSync);
    }
    static void End()=>Guard(()=>{
        quickHost=null;ClearSession();Unwatch();
        var old=hud;hud=null;inbox=new();stats.Clear();sent.Clear();
        if(GodotObject.IsInstanceValid(old))old!.QueueFree();
    });
    static void Begin()=>Guard(()=>{
        End();var layer=hud=new CanvasLayer{Layer=8,Name="LanCrewHud"};
        ((SceneTree)Engine.GetMainLoop()).Root.AddChild(layer);
        var box=new VBoxContainer{Position=new Vector2(16,128),CustomMinimumSize=new Vector2(310,0)};layer.AddChild(box);Layout(box);
        var tab=new Button{Text="队伍   ·   等待连接",ToggleMode=true};box.AddChild(tab);
        var panel=new PanelContainer{Visible=false};box.AddChild(panel);
        var rows=new VBoxContainer();panel.AddChild(rows);
        var history=new Label{CustomMinimumSize=new Vector2(310,0),AutowrapMode=TextServer.AutowrapMode.WordSmart,MaxLinesVisible=8};rows.AddChild(history);
        var input=new LineEdit{MaxLength=72,PlaceholderText="队伍消息"};rows.AddChild(input);
        var quick=new HBoxContainer();rows.AddChild(quick);
        var check=new Button{Text="开局检查"};rows.AddChild(check);
        check.Pressed+=()=>Guard(()=>Notice(box,Preflight()));
        var rebuild=new Button{Text="保存并重建",Visible=false};box.AddChild(rebuild);
        rebuild.Pressed+=()=>_=Decide(true);
        var actions=new HBoxContainer{Visible=false};rows.AddChild(actions);
        void Add(string text,Action action){var button=new Button{Text=text};actions.AddChild(button);button.Pressed+=()=>Guard(action);}
        Add("快速 SL",()=>Call("QuickReload","Request"));
        Add("同种重开",()=>_=Decide(true,Restart.Same));
        Add("随机重开",()=>_=Decide(true,Restart.Random));
        var lines=new Queue<string>();int unread=0;
        void Show(string line){lines.Enqueue(line);while(lines.Count>5)lines.Dequeue();history.Text=string.Join("\n",lines);if(!panel.Visible)unread++;}
        tab.Toggled+=open=>{panel.Visible=open;unread=0;if(!open)input.ReleaseFocus();};
        bool Ready()=>chat&&Active&&RunManager.Instance.IsInProgress;
        long last=-1000;
        void Submit(string raw)=>Guard(()=>{
            var text=Clean(raw);long now=System.Environment.TickCount64;
            if(text.Length==0||now-last<700)return;
            last=now;
            if(!Ready()){Show("队伍频道尚未连接");return;}
            bool host=Prop<ulong>("LanSession","LocalId")==1;
            var message=host?Clean(Name(1)+"："+text):text;
            if(!Send(message,host)){Show("消息未发出");return;}
            if(host)Show(message);input.Clear();input.ReleaseFocus();
        });
        input.TextSubmitted+=Submit;
        foreach(var word in new[]{"收到！","等一下","加油！","(＾▽＾)","T_T"}){var b=new Button{Text=word};quick.AddChild(b);b.Pressed+=()=>Submit(word);}
        var timer=new Godot.Timer{WaitTime=.5,ProcessMode=Node.ProcessModeEnum.Always};layer.AddChild(timer);
        timer.Timeout+=()=>Guard(()=>{
            if(layer!=hud)return;
            check.Visible=!RunManager.Instance.IsInProgress;
            actions.Visible=watched!=null && !dialog && RunManager.Instance.IsInProgress;
            rebuild.Visible=disconnected && watched!=null && !dialog && RunManager.Instance.IsInProgress;
            if(watched!=null && RunManager.Instance.IsInProgress)Guard(MarkSession);
            long now=System.Environment.TickCount64;
            for(int i=0;i<8 && inbox.TryDequeue(out var m);i++){
                if(!Ready())continue;
                if(!m.Relay){Show(m.Text);continue;}
                if(Prop<ulong>("LanSession","LocalId")!=1||!Prop<Dictionary<string,string>>("AdmissionTransport","Names").ContainsKey(m.Id.ToString())||now-sent.GetValueOrDefault(m.Id)<700)continue;
                sent[m.Id]=now;var line=Clean(Name(m.Id)+"："+m.Text);Show(line);Send(line,true);
            }
            var net=stats.Where(k=>now-k.Value.At<8000).Select(k=>new string(Clean(Name(k.Key)).Take(10).ToArray())+"   "+k.Value.Text).ToArray();
            var caption=(unread>0?$"[{unread}]  ":"")+(net.Length==0?"队伍   ·   等待采样":string.Join("\n",net));
            if(Active&&!Prop<bool>("RunStateTrust","Trusted"))caption="失步警告 · 请停止操作并重新组队\n"+caption;
            else if(now<until)caption=status+"\n"+caption;
            if(tab.Text!=caption)tab.Text=caption;
        });timer.Start();
    });
}
