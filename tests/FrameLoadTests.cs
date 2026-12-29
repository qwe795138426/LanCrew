using HarmonyLib;
using LanCrew;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using Sts2LanCoop.Mod;
using System.Reflection;
using Sts2LanCoop.Core;

static partial class Tests
{
    static void FrameLoadTests(){
        Console.WriteLine("BOUNDARY synthetic monotonic frames + real policy/Traffic/compiled IL; no Godot window, live network, engine layout or game latency measured.");
        foreach(var mode in new[]{"stable","sustained","boundary","spike666","sparse1.37pct","recovery","room"})FrameScenario(mode);
        FrameEdges();CaptionEdges();HudRttChurn();IdleWorkTests();FrameWorkTests();FrameSession();FrameCompiled();FrameAllocations();
    }
    static void FrameScenario(string mode){
        var traffic=new Plugin.Traffic();FrameLoad load=default;
        string room="A",last="";long at=0;int frame=0,builds=0,changes=0,logs=0,switches=0,bursts=0;
        long reduced=0;load.Sample(room,0);
        for(int now=0;now<=60000;now+=500){
            while(true){
                int delta=mode switch {
                    "stable"=>20,
                    "boundary"=>frame%20 < (frame/20%2==0?5:3)?40:20,
                    "spike666"=>frame==150?666:20,
                    "sparse1.37pct"=>frame==146?666:frame%73==0?40:20,
                    "recovery" or "room" when at>=30000=>20,
                    _=>40
                };
                if(at+delta>now)break;
                at+=delta;frame++;
                var high=load.High;if(high)reduced+=delta;
                if(load.Sample(room,at) is {} report){
                    bursts+=report.Bursts;
                    if(report.Slow>0){logs++;Console.WriteLine(mode+" "+report.Message);}
                }
                if(high!=load.High)switches++;
            }
            if(mode=="room" && now==30000){room="B";load.Sample(room,now);Check(!load.High && load.Samples==0,"room inherited pressure");}
            if(now%2000==0)traffic.Observe(2,45,0,now,true);
            int unread=now is >=20000 and <25000?1:0;
            var result=traffic.Caption(ref load,room,now,unread);
            var expected=HudFeedback.ChatTitle("同行 · "+traffic.Summary(now).text,unread);
            if(result is {} value){builds++;if(value.Caption!=last)changes++;last=value.Caption;}
            Check(last==expected,"state/unread stale: "+mode);
            if(mode=="recovery" && now>=31500)Check(!load.High,"late recovery");
        }
        Check(changes==3 && builds==(mode=="room"?4:3),"unchanged caption rebuilt: "+mode+" "+builds);
        Check(switches==(mode switch {"stable" or "boundary"=>0,"sustained" or "room"=>1,_=>2}),"switches: "+mode+" "+switches);
        if(mode is "spike666" or "sparse1.37pct")Check(bursts==1 && reduced is >=2000 and <=2500,"unbounded burst hold");
        Check(logs<=2 && (mode!="stable" || logs==0),"log frequency");
        Console.WriteLine($"PASS {mode}: frames={frame} switches={switches} reducedMs={reduced} logs={logs} HUD builds={builds}/121 textChanges={changes} staleState=0");
    }
    static void FrameEdges(){
        FrameLoad load=default;long now=0;
        void Block(int slow){for(int i=0;i<20;i++)load.Sample("A",now+=i<slow?34:20);}
        for(int i=0;i<200;i++)load.Sample(null,now+=40);
        Check(load.Samples==0 && !load.High,"non LAN");load.Sample("A",now);
        Block(5);Check(!load.High,"early entry");Block(6);Check(load.High,"entry");
        Block(3);Block(5);Check(load.High,"oscillation");
        Block(2);Check(load.High,"one quiet block released pressure");Block(2);Check(!load.High,"two quiet blocks did not recover");
        load=default;now=0;load.Sample("A",now);load.Sample("A",now+=99);Check(!load.High,"burst below threshold");
        load.Sample("A",now+=100);Check(load.High,"burst threshold");long spike=now;
        for(int i=0;i<99;i++)load.Sample("A",now+=20);
        Check(load.High && now-spike==1980,"short burst hold");load.Sample("A",now+=20);Check(!load.High,"finite cooldown");
        load.Sample("A",now+=666);Check(load.High,"second burst");
        load.Sample("B",now);Check(!load.High && load.Samples==0,"direct change");
        load.Sample("B",now+666);Check(load.High,"new room burst");load.Sample("B",now-1);Check(!load.High && load.Samples==0,"clock rollback");
        load.Sample(null,now);Check(!load.High && load.Samples==0,"leave");
        Console.WriteLine("PASS 34ms and 5/6/3/2 boundaries; two-block recovery; 99/100ms spike; finite 2000ms cooldown; leave/room/clock rollback");
    }
    static void CaptionEdges(){
        FrameLoad load=default;load.Sample("A",0);load.Sample("A",666);
        var view=new NetworkView(new LinkQuality(45,0,0,0),NetworkPhase.Healthy,NetworkIssue.None);
        Check(load.CaptionDue("A",666,view,0),"initial caption");
        Check(!load.CaptionDue("A",1166,view with {Quality=view.Quality with {At=1166}},0),"heartbeat timestamp invalidated caption");
        var changed=view with {Quality=view.Quality with {Rtt=46,At=1666}};
        Check(!load.CaptionDue("A",1666,changed,0) && load.CaptionDue("A",2166,changed,0),"RTT rate bound");
        Check(load.CaptionDue("A",2167,changed,1),"unread delayed");
        Check(load.CaptionDue("A",2168,changed with {Phase=NetworkPhase.Silent},1),"silence delayed");
        Check(load.CaptionDue("A",2169,changed with {Phase=NetworkPhase.Disconnected},1),"disconnect delayed");
        Check(!load.CaptionDue("A",9999,changed with {Phase=NetworkPhase.Disconnected,Quality=default},1),"invisible quality caused caption work");
        load.InvalidateCaption();Check(load.CaptionDue("A",10000,changed with {Phase=NetworkPhase.Disconnected},1),"reopen");
        var paint=new HudCaptionPaint("45ms","green");
        Check(paint.Change("46ms","green")== (true,false),"RTT repainted ink");
        Check(paint.Change("46ms","green")== (false,false),"duplicate writes");
        Check(paint.Change("46ms","red")== (false,true),"same-text ink change lost");
        var traffic=new Plugin.Traffic();load=default;load.Sample("A",0);
        traffic.Observe(2,45,0,0,true);
        Check(traffic.Caption(ref load,"A",0,0)!=null && traffic.Caption(ref load,"A",500,0)==null,"stable caption");
        Check(traffic.Caption(ref load,"A",3000,0)?.Caption.Contains("未响应")==true,"silent expiry");
        Check(traffic.Caption(ref load,"A",8000,0)?.Caption.Contains("过期")==true,"stale expiry");
        traffic.Disconnect(2,"synthetic",8001);Check(traffic.Caption(ref load,"A",8001,0)?.Caption.Contains("断开")==true,"disconnect");
        Check(traffic.Caption(ref load,"A",23001,0)?.Caption.Contains("待采样")==true,"notice expiry");
        // Different freshness/jitter data and sub-unit RTT must not hide a displayed digit change.
        foreach(double rtt in new[]{44.4,44.5,44.6,45.4,45.5,45.6})foreach(double other in new[]{44.4,44.5,44.6,45.4,45.5,45.6}){
            load=default;load.Sample("A",0);
            var a=new NetworkView(new LinkQuality(rtt,0,0,0),NetworkPhase.Healthy,0);
            var b=a with {Quality=a.Quality with {Rtt=other}};
            load.CaptionDue("A",0,a,0);
            bool due=load.CaptionDue("A",500,b,0);
            Check(due==(a.Title!=b.Title),"caption rounding mismatch: "+rtt+" -> "+other);
        }
        Console.WriteLine("PASS HUD dirty key: heartbeat/quality ignored, RTT-only bounded to 1500ms, phase/unread immediate; same-text ink change retained; reopen/expiry; text/ink independent");
    }
    static void HudRttChurn(){
        foreach(bool pressure in new[]{false,true}){
            FrameLoad load=default;load.Sample("A",0);long at=0,painted=-1500;
            var traffic=new Plugin.Traffic();HudCaptionPaint paint=default;int builds=0,text=0,ink=0;
            for(int now=0;now<60000;now+=500){
                int delta=pressure?40:20;while(at+delta<=now)load.Sample("A",at+=delta);
                traffic.Observe(2,45+now/500%4,0,now,true);
                var result=traffic.Caption(ref load,"A",now,0);
                if(result is {} caption){
                    builds++;painted=now;var changed=paint.Change(caption.Caption,caption.Ink);
                    if(changed.Text)text++;if(changed.Ink)ink++;
                }
                Check(now-painted<1500,"numeric caption starved");
            }
            Check(ink==1 && builds==text && (pressure?text is >=39 and <=43:text==120),"RTT repaint regression");
            Console.WriteLine($"PASS RTT changes every500ms pressure={pressure}: captionBuilds={builds}/120 textWrites={text} inkBatches={ink} (policy only, not native layout cost)");
        }
    }
    static void IdleWorkTests(){
        IdleWorkGate gate=default;var calls=new List<int>();
        for(int now=0;now<=15000;now+=100)if(gate.Due("A",now,true))calls.Add(now);
        Check(calls.SequenceEqual(new[]{0,5000,10000,15000}),"idle starvation or excessive work");
        Check(gate.Due("B",15100,true),"room inherited prefetch deadline");
        Check(!gate.Due("B",15600,false) && gate.Due("B",16100,false),"normal recovery cadence");
        Check(!gate.Due(null,16101,true) && gate.Due("C",16102,false),"leave/reenter");
        FrameWork.Publish("A",true,100);
        Check(FrameWork.Deferred("A",1100) && !FrameWork.Deferred("A",1101) && !FrameWork.Deferred("B",100) && !FrameWork.Deferred("A",99),"stale room/clock pressure");
        FrameWork.Publish(null,false,0);Check(!FrameWork.Deferred(100),"pressure after detach");
        var jobs=new FrameJobs();var seen=new List<int>();
        for(int i=0;i<4;i++){int n=i;jobs.Add(()=>seen.Add(n));}
        Check(jobs.Advance(1,0,true) && !jobs.Advance(1,1000,true) && !jobs.Advance(2,999,true),"optional frame bound");
        jobs.Add(()=>seen.Add(99),true);Check(jobs.Advance(2,999,true) && seen.Last()==99,"required role job starved");
        Check(!jobs.Advance(2,1000,true) && jobs.Advance(3,1000,true),"catchup");
        jobs.Advance(4,2000,true);jobs.Advance(5,3000,true);Check(jobs.Count==0,"optional job starvation");
        jobs.Add(()=>throw new IOException(),true);jobs.Add(()=>seen.Add(100),true);
        Fails<IOException>(()=>jobs.Advance(6,3001,true));Check(!jobs.Advance(6,3002,true) && jobs.Advance(7,3002,true),"exception swallowed or retried same frame");
        Console.WriteLine("PASS idle read-ahead 1s/5s, room/recovery progress, freshness expiry; optional icons <=1/s under pressure; required role/poll priority and <=1 job/frame, failures observable");
    }
    static void FrameWorkTests(){
        FrameWork.ResetWindow();
        using(var ui=FrameWork.Measure(FrameWork.Kind.Ui)){
            FrameWork.UiWrite(text:true,ink:true,layout:true);
            Check((FrameWork.TakeActivity()&FrameWork.Kind.Ui)!=0,"active UI missing");
            Check((FrameWork.TakeActivity()&FrameWork.Kind.Ui)!=0,"in-progress work forgotten");
        }
        Task.Run(()=>{using var work=FrameWork.Measure(FrameWork.Kind.ReadAhead);FrameWork.Failed(FrameWork.Kind.ReadAhead);}).GetAwaiter().GetResult();
        using(var work=FrameWork.Measure(FrameWork.Kind.Archive)){}
        using(var work=FrameWork.Measure(FrameWork.Kind.Resource)){}
        FrameLoad load=default;load.Sample("private-room-not-logged",0);
        var mask=FrameWork.TakeActivity();load.Sample("private-room-not-logged",666,mask);
        FrameLoad.Report? report=null;for(int i=0;i<1500;i++)report=load.Sample("private-room-not-logged",686+i*20)??report;
        var snapshot=FrameWork.Drain();
        Check(snapshot.Ui.Calls==1 && snapshot.Archive.Calls==1 && snapshot.ReadAhead is {Calls:1,Errors:1} && snapshot.Resource.Calls==1,"aggregate counts");
        Check(snapshot is {Text:1,Ink:1,Layout:1} && report is {UiNear:1,ArchiveNear:1,ReadNear:1,ResourceNear:1},"work correlation");
        Check(FrameWork.Drain()==default && FrameWork.TakeActivity()==0,"window retained stale work");
        var text=report!.Value.Message+" "+snapshot.Message;
        Check(!text.Contains("private") && text.Contains("interval-not-cause"),"private fields or unexplained causality");
        Console.WriteLine("PASS synthetic correlation "+text);
    }
    static void FrameSession(){
        var client=DispatchProxy.Create<INetClientGameService,NetworkServiceBoundary>();
        var boundary=(NetworkServiceBoundary)(object)client;
        var active=AccessTools.PropertySetter(typeof(LanSession),"Active");
        var service=AccessTools.PropertySetter(typeof(LanSession),"ClientService");var oldRoom=AdmissionTransport.Session;
        try {
            AdmissionTransport.AcceptHost("A");service.Invoke(null,[client]);Check(Plugin.FrameRoom(true)==null,"non LAN service");
            active.Invoke(null,[true]);Check(Plugin.FrameRoom(true)=="A" && Plugin.FrameRoom(false)==null,"owner gate");
            AdmissionTransport.AcceptHost("B");Check(Plugin.FrameRoom(true)=="B","room not updated");
            boundary.Online=false;Check(Plugin.FrameRoom(true)==null && boundary.Operations==0,"offline client");
            service.Invoke(null,[null]);Check(Plugin.FrameRoom(true)==null,"unbound service");
        } finally {service.Invoke(null,[null]);active.Invoke(null,[false]);AdmissionTransport.AcceptHost(oldRoom);}
        Console.WriteLine("PASS production LAN gate: inactive/replaced HUD/new room/disconnected/unbound service; network operations=0");
    }
    static void FrameCompiled(){
        static MethodBase[] Calls(MethodBase m)=>PatchProcessor.GetOriginalInstructions(m).Select(x=>x.operand).OfType<MethodBase>().ToArray();
        var warm=Calls(AccessTools.Method(typeof(SaveLibrary),"WarmIdle"));
        int At(Type type,string name)=>Array.FindIndex(warm,m=>m.DeclaringType==type && m.Name==name);
        Check(At(typeof(CheckpointReadAhead),"Clear")>=0 && At(typeof(CheckpointReadAhead),"Clear")<At(typeof(IdleWorkGate),"Due") &&
            At(typeof(IdleWorkGate),"Due")<At(typeof(SaveLibrary),"get_Catalog"),"idle gate bypassed invalidation or followed catalog path/IO");
        foreach(var name in new[]{"EnsureSaved","PublishReload","RestoreReloadPoint"}){
            var method=AccessTools.Method(typeof(SaveLibrary),name);
            Check(!Calls(AccessTools.AsyncMoveNext(method)).Any(m=>m.DeclaringType==typeof(IdleWorkGate) || m.DeclaringType==typeof(FrameLoad) || m.Name=="Deferred"),"critical save/reload throttled");
        }
        var tick=typeof(Plugin).GetNestedTypes(BindingFlags.NonPublic).SelectMany(t=>t.GetMethods(BindingFlags.NonPublic|BindingFlags.Instance))
            .Where(m=>m.GetMethodBody()!=null && !m.ContainsGenericParameters)
            .Select(m=>(Method:m,Calls:Calls(m))).Single(p=>p.Calls.Any(m=>m.DeclaringType==typeof(Plugin.Traffic) && m.Name=="Caption"));
        Check(!tick.Calls.Any(m=>m.DeclaringType==typeof(Plugin) && m.Name=="Prop"),"HUD tick reflection");
        Check(tick.Calls.Any(m=>m.DeclaringType==typeof(FrameWork) && m.Name=="Measure"),"UI timing absent");
        Console.WriteLine("PASS compiled IL: safety invalidation precedes idle pressure gate, gate precedes catalog construction; explicit save/publish/restore have no pressure gate; HUD timer body uses typed state (no Prop reflection)");
    }
    static void FrameAllocations(){
        FrameLoad load=default;long now=0;
        var view=new NetworkView(new LinkQuality(45,0,0,0),NetworkPhase.Healthy,0);
        void Run(int n){for(int i=0;i<n;i++){load.Sample("A",now+=40,FrameWork.TakeActivity());load.CaptionDue("A",now,view,0);FrameWork.Publish("A",load.High,now);_=FrameWork.Deferred("A",now);}}
        Run(2000);long before=GC.GetAllocatedBytesForCurrentThread();Run(100000);long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
        Check(bytes==0,"frame/unchanged caption/pressure allocations: "+bytes);
        for(int i=0;i<100;i++){using var work=FrameWork.Measure(FrameWork.Kind.Ui);}
        before=GC.GetAllocatedBytesForCurrentThread();for(int i=0;i<10000;i++){using var work=FrameWork.Measure(FrameWork.Kind.Ui);}
        long scopeBytes=GC.GetAllocatedBytesForCurrentThread()-before;Check(scopeBytes==0,"telemetry per-operation allocations");
        FrameWork.Publish(null,false,0);FrameWork.ResetWindow();
        Console.WriteLine($"PASS warmed synthetic samples=100000 + unchanged caption + activity/pressure: allocatedBytes={bytes}; telemetry scopes=10000 allocatedBytes={scopeBytes}; excludes strings/log output/native Godot");
    }
}
