using Godot;
using HarmonyLib;
using LanCrew;
using System.Text;

static partial class Tests {
    sealed class HudFramePublisher
    {
        internal event Action? Frame;
        internal int Count=>Frame?.GetInvocationList().Length??0;
        internal void Emit()=>Frame?.Invoke();
    }
    static void HudLifetimeTests()=>Test("HUD End 256 loaded managed lifetimes: detach once, reset pressure/inboxes, release traffic/chat closures (no native HUD)",_=>{
        var publisher=new HudFramePublisher();
        var weak=EndLoadedHud(publisher);
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        Check(publisher.Count==0 && weak.All(w=>!w.IsAlive),"HUD managed lifetime retained by publisher/static state");
        GC.KeepAlive(publisher);
    });
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static WeakReference[] EndLoadedHud(HudFramePublisher publisher)
    {
        // Exercise real End/Traffic/ChatControls; the frame publisher stands in for
        // SceneTree, not a claim that Begin's native controls/timers were executed.
        var weak=new List<WeakReference>();var bytes=Encoding.UTF8.GetBytes("离房前消息");
        for(int i=0;i<256;i++)
        {
            var current=new Plugin.Traffic();SetField("traffic",current);
            for(int j=0;j<24;j++)Check(current.Receive(1,false,bytes),"load inbox failed");
            Check(!current.Receive(1,false,bytes),"inbox cap lost");
            for(ulong peer=1;peer<=8;peer++){current.Observe(peer,120,.03,100,true);current.Record(peer,"fixture",100);}
            var controls=new Plugin.ChatControls(()=>{_=current.Summary(100);return "F6";},()=>true,_=>{},_=>{},()=>{});
            SetField("chatControls",controls);
            var inbox=Plugin.ChatInbox;
            var packet=ChatWire.Encode("00112233445566778899aabbccddeeff",1,"fixture");
            Check(inbox.Accept(packet,1,"00112233445566778899aabbccddeeff",1),"chat inbox not primed");
            int samples=0,detaches=0;
            void Sample(){samples++;_=current.Snapshot(100);}
            publisher.Frame+=Sample;
            SetField("detachHud",(Action)(()=>{publisher.Frame-=Sample;detaches++;}));
            Sts2LanCoop.Core.FrameWork.Publish("fixture-room",true,100);
            publisher.Emit();Check(samples==1 && publisher.Count==1,"frame fixture not attached");
            weak.Add(new(current));weak.Add(new(controls));weak.Add(new(inbox));
            Plugin.End();Plugin.End();publisher.Emit();
            var next=Field<Plugin.Traffic>("traffic");
            Check(detaches==1 && samples==1 && publisher.Count==0 && Field<Action?>("detachHud")==null &&
                Field<Plugin.ChatControls?>("chatControls")==null && !Plugin.ChatEditing &&
                !ReferenceEquals(current,next) && !ReferenceEquals(inbox,Plugin.ChatInbox) &&
                !Sts2LanCoop.Core.FrameWork.Deferred(100),"End retained callback/pressure/chat state");
            Plugin.ReceiveChat(1,false,bytes); // No HUD: delayed transport notification must not enqueue.
            current.Observe(1,900,.9,101,true); // A captured old sample cannot contaminate the new Traffic.
            Check(!next.Read(out _) && next.Snapshot(101)==null && next.Live(101).Length==0,"old-room traffic crossed End");
        }
        return weak.ToArray();
    }
    delegate bool NextPreview(out (ulong Id,string Text,bool Relay) message,out bool preview);
    static void HudTests(){
        Test("HUD click threshold, return path, cancellation and normalized placement across 600 layouts",_=>{
            var drag=new Plugin.HudDrag();
            drag.Start(new(11,20),new(42,53));
            Check(!drag.Moving&&drag.Move(new(18,20))==null,"click jitter");
            Check(drag.Move(new(19,20))==new Vector2(50,53)&&drag.Moving,"threshold");
            Check(drag.Move(new(11,20))==new Vector2(42,53)&&drag.Moving,"round trip toggled");
            drag.Cancel();Check(!drag.Held&&!drag.Moving&&drag.Move(new(500,800))==null,"scene cancel");
            foreach(var (width,height) in new[]{(320,180),(480,320),(800,600),(1280,720),(1920,1080),(3840,2160)})
            foreach(var (w,h) in new[]{(174,40),(230,180),(460,500),(640,1200)})
            foreach(float u in new[]{-1f,0,.32f,.75f,1.5f})
            foreach(float v in new[]{-1f,0,.42f,.8f,2f}){
                var (x,y,s)=Plugin.PlaceHud(width,height,w,h,1,u,v);
                Check(s>0&&s<=1&&x>=0&&y>=Math.Min(128,height*.5f)-.01f,"top edge");
                Check(x+w*s<=width+.01f&&y+h*s<=height-Math.Min(110,height*.35f)+.01f,"right/bottom edge");
                Check(x>=Math.Min(width*.34f,360)||y>=height*.38f-.01f,"portrait");
            }
            Check(Plugin.PlaceHud(1280,720,174,40,1,.5f,.5f)==(640,360,1),"position scaled incorrectly");
        });
        Test("HUD routine wait allowlist excludes decisions, warnings and modified messages",_=>{
            Check(Sts2LanCoop.Mod.ReloadUi.TemporaryWait("原版正在保存，请稍候再SL。"),"wait message blocked");
            foreach(var text in new[]{"原版正在保存，请稍候再SL。\n状态失步","上次归档失败，请先完成有效保存。","删除存档","本局已失败，请选择保留、读档重试或删除。","未知异常"})
                Check(!Sts2LanCoop.Mod.ReloadUi.TemporaryWait(text),"unsafe toast: "+text);
        });
        Test("HUD temporary preference save, legacy, reset and invalid coordinate pair",c=>{
            var path=Path.Combine(c.RootPath,"crew.json");
            object Read(string json)=>Invoke<object>("ParseOptions",json);
            var saved=Read("{\"HudX\":0.375,\"HudY\":0.625,\"Corner\":3,\"ConfirmEvery\":true}");
            Invoke("WriteOptions",path,saved);
            Check(Read(File.ReadAllText(path)).Equals(saved)&&!File.Exists(path+".tmp"),"saved position");
            var legacy=Read("{\"Corner\":3,\"ConfirmEvery\":true}");
            Check(!legacy.Equals(saved)&&legacy.Equals(Read("{\"HudX\":2,\"HudY\":0.2,\"Corner\":3,\"ConfirmEvery\":true}")),"invalid coordinate overwrote safety option");
            Invoke("WriteOptions",path,legacy);
            Check(Read(File.ReadAllText(path)).Equals(legacy),"reset position");
        });
        Test("HUD long Chinese, surrogate, hidden queue boundary, history and network badge",_=>{
            Check(Plugin.PreviewLine(new string('字',10000))==new string('字',35)+"…","Chinese overflow");
            Check(Plugin.PreviewLine(new string('字',34)+"🦊！")==new string('字',34)+"…","split surrogate");
            var traffic=Field<object>("traffic");
            T Bind<T>(string method) where T:Delegate=>AccessTools.Method(traffic.GetType(),method).CreateDelegate<T>(traffic);
            var receive=Bind<Func<ulong,bool,ReadOnlyMemory<byte>,bool>>("Receive");
            var next=Bind<NextPreview>("Next");
            Check(receive(1,false,Encoding.UTF8.GetBytes("隐藏时")),"hidden receive");
            Bind<Action>("SuppressPending")();
            Check(receive(1,false,Encoding.UTF8.GetBytes("关闭后")),"visible receive");
            Check(next(out var a,out bool first)&&!first&&a.Text=="隐藏时","stale preview");
            Check(next(out var b,out bool second)&&second&&b.Text=="关闭后","live preview suppressed");
            var summary=Bind<Func<long,(string text,string color)>>("Summary");
            var sample=Bind<Action<ulong,double,double,long,bool>>("Observe");
            sample(2,50,0,10,true);Check(summary(10)==("50ms · 流畅","9de4ce"),"green");
            sample(3,120,0,10,true);Check(summary(10)==("短时长延迟","f3d397"),"amber");
            sample(4,25,.05,10,true);Check(summary(10)==("短时丢包估值升高","f3d397"),"worst link");
            Check(summary(8010)==("样本过期","f3d397"),"stale sample");
            foreach(ulong id in new ulong[]{2,3,4})Bind<Action<ulong>>("Forget")(id);
        });
    }
}
