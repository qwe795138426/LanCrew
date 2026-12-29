using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using LanCrew;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static long NetTicks(int milliseconds)=>Stopwatch.Frequency*milliseconds/1000;
    static void TransportSchedulingTests()
    {
        BackgroundLeaseTests();
        BackgroundAdapterTests();
        RecoveryPumpTests();
        ReusableFlushTests();
        TransportTimingTests();
        TransportBindingTests();
        TransportPatchTests();
        NetworkNativeDisconnect();
        TransportAllocationTests();
        Console.WriteLine("PASS net-scheduling: synthetic clocks/focus/queues; real managed native disconnect and Harmony IL; NO engine window, socket, OS suspension or live game tested");
    }
    static void BackgroundLeaseTests()
    {
        for(int flags=0;flags<32;flags++){
            bool on=(flags&1)!=0,desktop=(flags&2)!=0,focus=(flags&4)!=0,pause=(flags&8)!=0,host=(flags&16)!=0;
            Check(BackgroundPollLease.Required(on,desktop,focus,pause,host)==(flags==19),"scope eligibility");
        }
        foreach(int foreground in new[]{0,1,15,30,60,144})foreach(bool idle in new[]{false,true}){
            var initial=new BackgroundEngineState(foreground,idle);var lease=new BackgroundPollLease();
            Check(lease.Step(false,initial)==initial && !lease.Held,"foreground mutated");
            var bg=lease.Step(true,initial);
            Check(bg.MaxFps>0 && bg.MaxFps<=30 && bg.MaxFps==(foreground>0?Math.Min(30,foreground):30) && !bg.LowProcessor,"unbounded/stricter cap overwritten");
            for(int i=0;i<44;i++)Check(lease.Step(true,bg)==bg && lease.Held,"duplicate unfocused tick changed baseline");
            Check(lease.Step(false,bg)==initial && !lease.Held,"focus/disable/leave/fault failed to restore");
            Check(lease.Step(false,initial)==initial,"double release");
        }
        var state=new BackgroundEngineState(144,true);var borrowed=new BackgroundPollLease();
        var background=borrowed.Step(true,state);
        var user=new BackgroundEngineState(75,false);
        Check(borrowed.Step(true,user)==new BackgroundEngineState(75,true) && borrowed.Yielded && !borrowed.Held,"competing FPS writer overwritten / other borrowed field leaked");
        Check(borrowed.Step(true,user)==user,"yield did not persist");
        Check(borrowed.Step(false,user)==user,"restored stale foreground value");
        Check(borrowed.Step(true,user)==new BackgroundEngineState(30,false),"new focus cycle not rearmed");
        Check(borrowed.Step(false,new(30,true))==new BackgroundEngineState(75,true),"competing idle writer overwritten");
        // Native background handler: release BEFORE its save/restore, acquire AFTER.
        var coordinated=new BackgroundPollLease();var engine=new BackgroundEngineState(144,true);
        engine=coordinated.Step(false,engine);var nativeSaved=engine.MaxFps;engine=engine with{MaxFps=30};
        engine=coordinated.Step(true,engine);engine=coordinated.Step(false,engine);
        engine=engine with{MaxFps=nativeSaved};engine=coordinated.Step(false,engine);
        Check(engine==new BackgroundEngineState(144,true),"native foreground restore captured borrowed cap");
        bool enabled=Plugin.BackgroundPollingEnabled;
        try{Plugin.BackgroundPollingEnabled=false;Check(!OwnerTransportLoop.Enabled,"public off switch");Plugin.BackgroundPollingEnabled=true;Check(OwnerTransportLoop.Enabled,"public on switch");}
        finally{Plugin.BackgroundPollingEnabled=enabled;}
        foreach(int notification in new[]{(int)MainLoop.NotificationApplicationFocusIn,(int)MainLoop.NotificationApplicationFocusOut,
            (int)MainLoop.NotificationApplicationPaused,(int)MainLoop.NotificationApplicationResumed,(int)Node.NotificationWMCloseRequest})
            Check(OwnerTransportLoop.FocusEvent(notification),"missing focus/pause/quit hook");
        Check(!OwnerTransportLoop.FocusEvent(999),"unrelated notification consumed");
        Console.WriteLine("PASS 12: 32 scope combinations; 12 saved caps/idle pairs; 44 duplicate unfocused ticks; foreground/disable/leave/fault restore; competing writes; native focus ordering; in-memory off/on");
    }
    static int syntheticMaxFps,syntheticSleep;
    static bool failSleep;
    static bool ReadSleep(ref int __result){__result=syntheticSleep;return false;}
    static bool WriteSleep(int __0){if(failSleep){failSleep=false;throw new InvalidOperationException("synthetic sleep setter");}syntheticSleep=__0;return false;}
    static bool syntheticIdle,failFps,failIdle;
    static bool ReadSyntheticFps(ref int __result){__result=syntheticMaxFps;return false;}
    static bool ReadSyntheticIdle(ref bool __result){__result=syntheticIdle;return false;}
    static bool WriteSyntheticFps(int value){if(failFps){failFps=false;throw new InvalidOperationException("synthetic setter fault");}syntheticMaxFps=value;return false;}
    static bool WriteSyntheticIdle(bool value){if(failIdle){failIdle=false;throw new InvalidOperationException("synthetic setter fault");}syntheticIdle=value;return false;}
    static void BackgroundAdapterTests()
    {
        // Stub only six engine property accessors; execute the production lease
        // adapter (including partial-write recovery). No native Godot call/window.
        var targets=new[]{AccessTools.PropertyGetter(typeof(Engine),nameof(Engine.MaxFps)),AccessTools.PropertySetter(typeof(Engine),nameof(Engine.MaxFps)),
            AccessTools.PropertyGetter(typeof(OS),nameof(OS.LowProcessorUsageMode)),AccessTools.PropertySetter(typeof(OS),nameof(OS.LowProcessorUsageMode)),
                AccessTools.PropertyGetter(typeof(OS),nameof(OS.LowProcessorUsageModeSleepUsec)),AccessTools.PropertySetter(typeof(OS),nameof(OS.LowProcessorUsageModeSleepUsec))};
        var handlers=new[]{nameof(ReadSyntheticFps),nameof(WriteSyntheticFps),nameof(ReadSyntheticIdle),nameof(WriteSyntheticIdle),nameof(ReadSleep),nameof(WriteSleep)};
        var refresh=AccessTools.Method(typeof(OwnerTransportLoop),"Refresh");var leaseField=AccessTools.Field(typeof(OwnerTransportLoop),"lease");
        try{
            for(int i=0;i<targets.Length;i++)Hooks.Patch(targets[i],prefix:new HarmonyMethod(typeof(Tests),handlers[i]));
            // Godot 4.5.1 OS::get_frame_delay(false) honors sleep even when low-power mode is off.
            syntheticMaxFps=144;syntheticIdle=false;syntheticSleep=1_000_000;
            refresh.Invoke(null,[true]);
            int noDrawDelay=Math.Max(syntheticSleep,1_000_000/syntheticMaxFps);
            Console.WriteLine("BACKGROUND no-draw usec="+noDrawDelay);
            Check(noDrawDelay==33333,"background lease left one-second non-draw sleep");
            refresh.Invoke(null,[false]);Check(syntheticSleep==1_000_000,"sleep not restored");
            refresh.Invoke(null,[true]);syntheticSleep=700_000;refresh.Invoke(null,[true]);refresh.Invoke(null,[false]);
            Check(syntheticSleep==700_000 && syntheticMaxFps==144,"competing sleep writer lost");
            foreach(bool acquire in new[]{true,false}){
                syntheticSleep=1_000_000;syntheticIdle=true;syntheticMaxFps=144;
                if(!acquire)refresh.Invoke(null,[true]);
                failSleep=true;Fails<InvalidOperationException>(()=>refresh.Invoke(null,[acquire]));
                refresh.Invoke(null,[false]);
                Check(syntheticSleep==1_000_000 && syntheticIdle && syntheticMaxFps==144,"sleep fault left borrowed state");
            }
            syntheticSleep=6900;
            foreach(int fault in new[]{0,1,2,3,4}){
                leaseField.SetValue(null,default(BackgroundPollLease));syntheticMaxFps=144;syntheticIdle=true;
                failFps=fault==1;failIdle=fault==2;
                if(fault is 1 or 2)Fails<InvalidOperationException>(()=>refresh.Invoke(null,[true]));
                else refresh.Invoke(null,[true]);
                if(fault is 3 or 4){failFps=fault==3;failIdle=fault==4;Fails<InvalidOperationException>(()=>refresh.Invoke(null,[false]));}
                refresh.Invoke(null,[false]);
                Check(syntheticMaxFps==144 && syntheticIdle && !((BackgroundPollLease)leaseField.GetValue(null)!).Held,"adapter failed to unwind partial write "+fault);
            }
            foreach(bool fpsFault in new[]{true,false}){
                syntheticMaxFps=120;syntheticIdle=true;refresh.Invoke(null,[true]);
                failFps=fpsFault;failIdle=!fpsFault;OwnerTransportLoop.Stop();
                Check(syntheticMaxFps==120 && syntheticIdle && !((BackgroundPollLease)leaseField.GetValue(null)!).Held,"direct Stop lost lease after transient setter failure");
            }
            syntheticMaxFps=0;syntheticIdle=false;refresh.Invoke(null,[true]);Check(syntheticMaxFps==30 && !syntheticIdle,"adapter failed to cap unlimited render");
            syntheticMaxFps=72;refresh.Invoke(null,[true]);refresh.Invoke(null,[false]);Check(syntheticMaxFps==72,"adapter overwrote newer runtime preference");
        }finally{
            leaseField.SetValue(null,default(BackgroundPollLease));failFps=failIdle=false;
            foreach(var target in targets)Hooks.Unpatch(target,HarmonyPatchType.Prefix,Hooks.Id);
        }
        Console.WriteLine("PASS production background adapter with synthetic engine accessors: acquire/release, four partial setter faults + retry, direct Stop retry, 0 -> 30 cap, competing write; no actual engine or OS setting touched");
    }
    static void RecoveryPumpTests()
    {
        var gate=new EarlyTransportGate();
        Check(gate.Enter(1) && !gate.Enter(2),"nested early callback admitted");gate.Exit();
        Check(!gate.Enter(1) && gate.Enter(2),"frame gate");gate.Exit();
        var budget=new ReceiveBudget();budget.Begin(1,0);Check(budget.EventLimit==64,"baseline budget changed");
        budget.Pause(0);budget.Begin(2,NetTicks(666));
        Check(budget.Recovering && budget.EventLimit==16 && budget.ByteLimit==64*1024 && budget.TimeLimit==ReceiveBudget.Ticks/4,"long-frame ramp not entered");
        for(int i=0;i<16;i++){Check(budget.TryHostPoll(NetTicks(666)),"early event cap");budget.Count(1);}
        Check(!budget.TryHostPoll(NetTicks(666)),"event cap exceeded");budget.Pause(NetTicks(666));
        budget.Begin(2,NetTicks(667));Check(!budget.TryHostPoll(NetTicks(667)),"early/native same-frame extra credit");budget.Pause(NetTicks(667));
        foreach(var (frame,ms,cap) in new[]{(3UL,682,32),(4UL,698,48),(5UL,714,64)}){
            budget.Begin(frame,NetTicks(ms));Check(budget.EventLimit==cap,"recovery ramp order");budget.Pause(NetTicks(ms));
        }
        budget.Begin(6,NetTicks(1714));Check(budget.EventLimit==16,"repeated 1 FPS did not remain conservative");budget.Count(65536);
        Check(!budget.TryHostPoll(NetTicks(1714)),"recovery byte cap bypass");
        budget=default;budget.Begin(1,0);budget.Pause(0);budget.Begin(2,NetTicks(100));
        Check(budget.TryHostPoll(NetTicks(100)+budget.TimeLimit*2),"first nonblocking poll starved after preemption");
        Check(!budget.TryHostPoll(NetTicks(100)+budget.TimeLimit*2),"second poll bypassed recovery time cap");
        // Synthetic ENet FIFO: disconnect is an ordered native event, never lifted
        // over application packets and never delayed by an artificial liveness rule.
        var queue=new Queue<(int Sequence,bool Disconnect)>(Enumerable.Range(0,121).Select(i=>(i,i==100)));
        budget=default;budget.Begin(0,0);budget.Pause(0);
        int consumed=0,disconnects=0,passes=0;
        for(ulong frame=1;queue.Count>0;frame++){
            long now=NetTicks(666+(int)frame*16);budget.Begin(frame,now);int batch=0;
            while(queue.Count>0 && budget.TryHostPoll(now)){
                var item=queue.Dequeue();Check(item.Sequence==consumed++,"native order changed");
                if(item.Disconnect)disconnects++;budget.Count(64);batch++;
            }
            Check(batch<=budget.EventLimit && batch<=64,"catch-up drain escaped hard ceiling");budget.Pause(now);
            budget.Begin(frame,now);Check(queue.Count==0 || !budget.TryHostPoll(now),"late callback refilled budget");budget.Pause(now);passes++;
        }
        Check(consumed==121 && disconnects==1 && passes==4,"backlog lost/duplicated or not spread across frames");
        var flush=new FlushGate();Check(flush.Schedule(1,out var old),"queue first flush");flush.Reset();
        Check(flush.Schedule(1,out var current) && !flush.Take(old) && flush.Take(current) && !flush.Take(current) && !flush.Schedule(1,out _),"deferred/early flush crossed room or duplicated");
        Console.WriteLine("PASS 13/14: 666ms stall -> caps 16/32/48/64, 64KiB/0.5ms first slice; shared early/native budget; 121 ordered events including disconnect over 4 frames; no catch-up timer; stale flush ticket rejected");
    }
    static void ReusableFlushTests()
    {
        var type=typeof(OutboundBatch).GetNestedType("DeferredFlush",BindingFlags.NonPublic)!;
        var live=AccessTools.Field(typeof(OutboundBatch),"callback");var ticket=AccessTools.Field(type,"ticket");var run=AccessTools.Method(type,"Run");
        var gate=(FlushGate)AccessTools.Field(typeof(OutboundBatch),"gate").GetValue(null)!;
        // Callback holders only. No Callable constructor/queue or native flush.
        var old=RuntimeHelpers.GetUninitializedObject(type);var replacement=RuntimeHelpers.GetUninitializedObject(type);
        Check(!LanSession.Active,"flush fixture must not enter a native connection");
        try{
            OutboundBatch.Reset();live.SetValue(null,old);Check(gate.Schedule(1,out var first),"flush schedule");ticket.SetValue(old,first);run.Invoke(old,null);
            Check(!gate.Take(first),"early/deferred duplicated same ticket");
            Check(gate.Schedule(2,out var second),"next burst schedule");ticket.SetValue(old,second);run.Invoke(old,null);
            Check(!gate.Take(second),"reusable wake did not consume current ticket");
            OutboundBatch.Reset();live.SetValue(null,replacement);Check(gate.Schedule(2,out var next),"replacement burst");
            ticket.SetValue(old,next);run.Invoke(old,null);Check(gate.Take(next),"old wake consumed a replacement room ticket");
        }finally{OutboundBatch.Reset();}
        Console.WriteLine("PASS production reusable flush wake gate: early/deferred once, next burst eligible, old callback holder cannot consume replacement-room ticket; no Callable/native flush executed");
    }
    static void TransportTimingTests()
    {
        TransportMetrics metrics=default;
        // User-observed shape represented only as a synthetic clock, not a reproduction.
        for(int second=0;second<=44;second++){
            long at=NetTicks(second*1000);metrics.Poll(at,at+NetTicks(1),second%2==0,100);
            metrics.Dispatched(at+NetTicks(1),at+NetTicks(3));metrics.Slice(false,true);
            if(second%10==0 && second!=0){
                Check(metrics.Roll(at,out var report) && report.Polls==(second==10?11:10) && report.MaxPollGap==NetTicks(1000) && report.LocalDelay,"1 FPS local scheduling evidence lost");
                Console.WriteLine("SYNTHETIC background "+report.Text);
            }else Check(!metrics.Roll(at,out _),"aggregate too frequent");
        }
        metrics=default;metrics.Poll(0,NetTicks(1),false,0);
        metrics.Poll(NetTicks(666),NetTicks(667),true,120);
        metrics.Dispatched(NetTicks(667),NetTicks(692));
        metrics.Sent(NetTicks(700),NetTicks(704),120,false);metrics.Sent(NetTicks(704),NetTicks(705),90,true);
        metrics.Flushed(NetTicks(705),NetTicks(1371),NetTicks(1373));metrics.Slice(true,true);
        var stall=metrics.Snapshot();
        Check(stall.Polls==2 && stall.Receives==1 && stall.ReceivedBytes==120 && stall.Sends==2 && stall.SendFaults==1 &&
            stall.SendPayloadBytes==210 && stall.Dispatch.Peak==NetTicks(25) && stall.FlushWait.Peak==NetTicks(666) && stall.LocalDelay,"boundary timings/counters");
        Console.WriteLine("SYNTHETIC foreground "+stall.Text);
        metrics=default;metrics.Poll(0,0,false,0);metrics.Poll(NetTicks(16),NetTicks(16),true,12);
        var noLocal=metrics.Snapshot();
        Check(!noLocal.LocalDelay && noLocal.Text.Contains("link-or-peer-unresolved") && noLocal.Text.Contains("oneWay=unmeasured") && noLocal.Text.Contains("wireQueue=unmeasured"),"normal local sampling blamed/estimated link");
        Check(!noLocal.Text.Contains("ping") && !noLocal.Text.Contains("heartbeat"),"new heartbeat/RTT fabricated");
        metrics.Poll(NetTicks(32),NetTicks(32),false,0,disconnected:true);
        Check(metrics.Snapshot().Disconnects==1 && metrics.Snapshot().Receives==1,"disconnect counted as receive/liveness");
        metrics=default;Check(!metrics.HasSamples && metrics.Snapshot()==default,"room did not clear all timing state");
        Console.WriteLine("PASS 15/16: actual service-call vs event counts; send API calls NOT delivery; local stall vs link/peer unresolved; dispatch and deferred queue duration; fixed 10s windows; reset and no one-way inference");
    }
    static void TransportBindingTests()
    {
        var log=AccessTools.Method(typeof(MegaCrit.Sts2.Core.Logging.Logger),"GetIsRunningFromGodotEditor");
        var version=AccessTools.Method(typeof(PeerVersionInfo),"LocalDefault");
        Hooks.Patch(log,prefix:new HarmonyMethod(typeof(Tests),nameof(OutsideEditor)));
        Hooks.Patch(version,prefix:new HarmonyMethod(typeof(Tests),nameof(TestPeerVersion)));
        var active=AccessTools.PropertySetter(typeof(LanSession),"Active");var hostSet=AccessTools.PropertySetter(typeof(LanSession),"HostedService");
        var clientSet=AccessTools.PropertySetter(typeof(LanSession),"ClientService");
        var original=Console.Out;using var output=new StringWriter();
        TransportMetrics Read()=>(TransportMetrics)AccessTools.Field(typeof(TransportObservation),"metrics").GetValue(null)!;
        try{
            var host=GameBuild.Host();var transport=new ENetHost(host);
            AccessTools.Field(typeof(NetHostGameService),"_netHost").SetValue(host,transport);
            active.Invoke(null,[true]);hostSet.Invoke(null,[host]);TransportObservation.Bind(transport);
            ServicePhaseTest(host,transport);
            var stamp=TransportObservation.Begin(transport);Check(stamp.Generation!=0,"host not bound");
            TransportObservation.Sent(transport,stamp,100,false);Check(Read().Snapshot().Sends==1,"host send observation missing");
            var poll=AccessTools.Method(typeof(ENetConnectionExtension),nameof(ENetConnectionExtension.TryService));
            Hooks.Patch(poll,prefix:new HarmonyMethod(typeof(Tests),nameof(SyntheticServiceBoundary)));
            try{
                serviceFixture=new(new ENetServiceData?[]{new(){type=ENetConnection.EventType.Connect},
                    new(){type=ENetConnection.EventType.Receive,packetData=new byte[123]},null,new(){type=ENetConnection.EventType.Disconnect}});
                for(int i=0;i<4;i++)TransportObservation.Poll(null!,out _,transport);
                Check(Read().Snapshot() is {Polls:4,Receives:1,ReceivedBytes:123,Connects:1,Disconnects:1},"production service boundary measurement");
            }finally{Hooks.Unpatch(poll,HarmonyPatchType.Prefix,Hooks.Id);serviceFixture.Clear();}
            var other=new Thread(()=>Check(TransportObservation.Begin(transport)==default,"foreign thread accepted"));other.Start();other.Join();
            Console.SetOut(output);TransportObservation.Reset();Console.SetOut(original);
            TransportObservation.Bind(transport);TransportObservation.Dispatched(transport,stamp);
            Check(!Read().HasSamples && Read().Snapshot().Dispatch.Count==0,"old stamp crossed reset");
            hostSet.Invoke(null,[null]);
            var client=(NetClientGameService)RuntimeHelpers.GetUninitializedObject(typeof(NetClientGameService));
            var native=(ENetClient)RuntimeHelpers.GetUninitializedObject(typeof(ENetClient));
            AccessTools.PropertySetter(typeof(NetClientGameService),"NetClient").Invoke(client,[native]);clientSet.Invoke(null,[client]);
            TransportObservation.Bind(native);stamp=TransportObservation.Begin(native);Check(stamp.Generation!=0,"client not bound");
            TransportObservation.Sent(native,stamp,20,true);
            Check(Read().Snapshot() is {Sends:1,SendFaults:1,SendPayloadBytes:20},"client inherited host counters");
            Check(TransportObservation.Begin(transport)==default,"old transport accepted");
            ClientScopeResetTest(native);
            Console.SetOut(output);TransportObservation.Reset();Console.SetOut(original);
            Check(!Read().HasSamples,"departed metrics retained");
            var text=output.ToString();Check(text.Contains("role=host") && text.Contains("role=client") && !text.Contains("secret") && !text.Contains("PeerId") && !text.Contains("Session"),"aggregate privacy/scope");
        }finally{
            Console.SetOut(original);TransportObservation.Reset();clientSet.Invoke(null,[null]);hostSet.Invoke(null,[null]);active.Invoke(null,[false]);
            Hooks.Unpatch(log,HarmonyPatchType.Prefix,Hooks.Id);Hooks.Unpatch(version,HarmonyPatchType.Prefix,Hooks.Id);
        }
        Console.WriteLine("PASS endpoint binding: production Poll wrapper over 4 synthetic service results; host/client separated; generation invalidation; departed owner and foreign managed thread rejected; no endpoint/identity/payload retained in output");
    }
    static ulong syntheticProcessFrame;
    static bool ReadSyntheticFrame(ref ulong __result){__result=syntheticProcessFrame;return false;}
    static int syntheticUpdates;
    static bool FailTransportUpdate(){syntheticUpdates++;throw new InvalidOperationException("synthetic native transport fault");}
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void FaultingFocusHandler(int what,Action inside)
    {
        inside();
        throw new InvalidOperationException("synthetic focus fault");
    }
    static void ServicePhaseTest(NetHostGameService host,ENetHost transport)
    {
        var frames=AccessTools.Method(typeof(Engine),nameof(Engine.GetProcessFrames));
        var names=new[]{"tree","service","transport","thread","serviceGate","executing","gate","stopping","desktop","focused","nextFocus","enabled","lease","borrowedCap"};
        var fields=names.Select(n=>AccessTools.Field(typeof(OwnerTransportLoop),n)).ToArray();var saved=fields.Select(f=>f.GetValue(null)).ToArray();
        var connected=AccessTools.Field(typeof(ENetHost),"_isConnected");var was=connected.GetValue(transport);
        Hooks.Patch(frames,prefix:new HarmonyMethod(typeof(Tests),nameof(ReadSyntheticFrame)));
        try{
            connected.SetValue(transport,true);fields[0].SetValue(null,RuntimeHelpers.GetUninitializedObject(typeof(SceneTree)));
            fields[1].SetValue(null,host);fields[2].SetValue(null,transport);fields[3].SetValue(null,System.Environment.CurrentManagedThreadId);fields[4].SetValue(null,default(EarlyTransportGate));
            syntheticProcessFrame=7;Check(OwnerTransportLoop.AllowService(host,out bool first) && first,"early native service skipped");
            syntheticProcessFrame=8;Check(!OwnerTransportLoop.AllowService(host,out bool nested) && !nested,"nested service admitted");
            OwnerTransportLoop.FinishService(host,first);syntheticProcessFrame=7;
            Check(!OwnerTransportLoop.AllowService(host,out _),"late native service duplicated early work");
            syntheticProcessFrame=8;Check(OwnerTransportLoop.AllowService(host,out first) && first,"next frame service skipped");OwnerTransportLoop.FinishService(host,first);
            Check(OwnerTransportLoop.AllowService(new object(),out bool foreign) && !foreign,"unrelated service modified");
            syntheticProcessFrame=9;
            bool allowed=true;
            var worker=new Thread(()=>allowed=OwnerTransportLoop.AllowService(host,out _));worker.Start();worker.Join();
            Check(!allowed && OwnerTransportLoop.AllowService(host,out first) && first,"foreign caller ran or consumed owner service ticket");
            fields[0].SetValue(null,null);
            Check(!OwnerTransportLoop.AllowService(host,out _),"teardown released running service before finalizer");
            OwnerTransportLoop.FinishService(host,first);
            Check(OwnerTransportLoop.AllowService(host,out bool detached) && !detached,"detached driver suppressed native fallback");
            fields[0].SetValue(null,RuntimeHelpers.GetUninitializedObject(typeof(SceneTree)));
            var update=AccessTools.Method(typeof(ENetHost),nameof(ENetHost.Update));
            try{
                Hooks.CreateClassProcessor(typeof(ServiceUpdatePhase)).Patch();
                Hooks.Patch(update,prefix:new HarmonyMethod(typeof(Tests),nameof(FailTransportUpdate)));
                syntheticProcessFrame=10;syntheticUpdates=0;
                AccessTools.Method(typeof(OwnerTransportLoop),"Tick").Invoke(null,null);
                host.Update();
                Check(syntheticUpdates==1 && (bool)fields[7].GetValue(null)!,"faulted early update retried in native late phase");
                var accessors=new[]{AccessTools.PropertyGetter(typeof(Engine),nameof(Engine.MaxFps)),AccessTools.PropertySetter(typeof(Engine),nameof(Engine.MaxFps)),
                    AccessTools.PropertyGetter(typeof(OS),nameof(OS.LowProcessorUsageMode)),AccessTools.PropertySetter(typeof(OS),nameof(OS.LowProcessorUsageMode)),
                AccessTools.PropertyGetter(typeof(OS),nameof(OS.LowProcessorUsageModeSleepUsec)),AccessTools.PropertySetter(typeof(OS),nameof(OS.LowProcessorUsageModeSleepUsec))};
                var handlers=new[]{nameof(ReadSyntheticFps),nameof(WriteSyntheticFps),nameof(ReadSyntheticIdle),nameof(WriteSyntheticIdle),nameof(ReadSleep),nameof(WriteSleep)};
                try{
                    for(int i=0;i<accessors.Length;i++)Hooks.Patch(accessors[i],prefix:new HarmonyMethod(typeof(Tests),handlers[i]));
                    fields[7].SetValue(null,false);fields[8].SetValue(null,true);fields[9].SetValue(null,false);
                    fields[10].SetValue(null,long.MaxValue);fields[11].SetValue(null,true);
                    syntheticMaxFps=144;syntheticIdle=true;
                    var refresh=AccessTools.Method(typeof(OwnerTransportLoop),"Refresh");
                    refresh.Invoke(null,[true]);Check(syntheticMaxFps==30 && !syntheticIdle,"lease not held before fault");
                    syntheticProcessFrame=11;failFps=true;syntheticUpdates=0;
                    var tick=AccessTools.Method(typeof(OwnerTransportLoop),"Tick");tick.Invoke(null,null);
                    Check(!failFps && syntheticIdle && syntheticMaxFps==30 && (bool)fields[7].GetValue(null)! &&
                        ((BackgroundPollLease)fields[12].GetValue(null)!).Held,"partial lease fault not retained");
                    tick.Invoke(null,null);host.Update();
                    Check(syntheticUpdates==1 && fields[0].GetValue(null)!=null,"combined failure lost same-frame service ticket");
                    syntheticProcessFrame=12;tick.Invoke(null,null);
                    Check(syntheticMaxFps==144 && syntheticIdle && fields[0].GetValue(null)==null &&
                        !((BackgroundPollLease)fields[12].GetValue(null)!).Held && OwnerTransportLoop.AllowService(host,out var once) && !once,"next frame cleanup/fallback");
                    Console.WriteLine("PASS combined Update + FPS restore fault: same-frame guarded, next-frame restore and native fallback");
                    // QuickReload.Tick is registered before the room's ProcessFrame
                    // handler. Reproduce its service call on the first recovery frame.
                    void Reattach()
                    {
                        fields[0].SetValue(null,RuntimeHelpers.GetUninitializedObject(typeof(SceneTree)));
                        fields[1].SetValue(null,host);fields[2].SetValue(null,transport);fields[3].SetValue(null,System.Environment.CurrentManagedThreadId);
                        fields[10].SetValue(null,long.MaxValue);fields[11].SetValue(null,true);refresh.Invoke(null,[true]);
                    }
                    Reattach();
                    syntheticProcessFrame=13;failIdle=true;syntheticUpdates=0;tick.Invoke(null,null);
                    Check(!failIdle && !syntheticIdle && syntheticMaxFps==30 && syntheticUpdates==1,"idle restore fault missing");
                    host.Update();
                    syntheticProcessFrame=14;Fails<InvalidOperationException>(()=>((INetGameService)host).Update());
                    tick.Invoke(null,null);
                    Check(syntheticIdle && syntheticMaxFps==144,"lease not restored after earlier SL pump");
                    host.Update();
                    Check(syntheticUpdates==2,"detach duplicated earlier SL pump in recovery frame");
                    syntheticProcessFrame=15;tick.Invoke(null,null);
                    Check(fields[0].GetValue(null)==null,"driver failed to detach after SL pump");
                    Fails<InvalidOperationException>(()=>host.Update());
                    Check(syntheticUpdates==3,"native fallback did not enter transport");
                    Console.WriteLine("PASS Update + idle restore fault, SL-order service before recovery Tick, late native retry blocked, detached fallback reached transport");
                    foreach(var fault in new[]{"focus","setter","toggle"}){
                        Reattach();syntheticProcessFrame++;syntheticUpdates=0;
                        Fails<InvalidOperationException>(()=>((INetGameService)host).Update());
                        const int focus=(int)MainLoop.NotificationApplicationFocusIn;
                        if(fault=="focus")OwnerTransportLoop.AfterFocus(focus,true);
                        else {
                            failFps=true;
                            if(fault=="setter")OwnerTransportLoop.BeforeFocus(focus);
                            else OwnerTransportLoop.SetEnabled(false);
                        }
                        tick.Invoke(null,null);host.Update();
                        Check(syntheticUpdates==1 && syntheticIdle && syntheticMaxFps==144,"lost SL ticket during "+fault);
                        OwnerTransportLoop.AfterFocus((int)Node.NotificationWMCloseRequest,false);
                        Check(fields[0].GetValue(null)==null && fields[1].GetValue(null)==null,"quit did not detach");
                    }
                    Console.WriteLine("PASS focus handler, release setter and toggle faults retain SL-order ticket; quit detaches immediately");
                    // Run the real Harmony pair around a managed callback that tears down
                    // the old driver and installs a replacement before unwinding.
                    var handler=AccessTools.Method(typeof(Tests),nameof(FaultingFocusHandler));
                    try{
                        Hooks.Patch(handler,prefix:new HarmonyMethod(typeof(HostBackgroundFocus),"Prefix"),
                            finalizer:new HarmonyMethod(typeof(HostBackgroundFocus),"Finalizer"));
                        foreach(bool replace in new[]{false,true}){
                            Reattach();
                            Fails<InvalidOperationException>(()=>FaultingFocusHandler((int)MainLoop.NotificationApplicationFocusOut,()=>{
                                Check(syntheticMaxFps==144 && syntheticIdle,"old lease not released before handler");
                                if(!replace)return;
                                OwnerTransportLoop.Stop();Reattach();
                                var next=GameBuild.Host();var native=new ENetHost(next);
                                AccessTools.Field(typeof(NetHostGameService),"_netHost").SetValue(next,native);
                                fields[1].SetValue(null,next);fields[2].SetValue(null,native);
                            }));
                            Check((bool)fields[7].GetValue(null)! == !replace &&
                                ((BackgroundPollLease)fields[12].GetValue(null)!).Held==replace &&
                                syntheticMaxFps==(replace?30:144) && syntheticIdle!=replace,
                                replace?"old focus exception disabled replacement driver":"current focus exception failed to stop driver");
                            OwnerTransportLoop.Stop();
                        }
                    }finally{Hooks.Unpatch(handler,HarmonyPatchType.All,Hooks.Id);OwnerTransportLoop.Stop();}
                    Console.WriteLine("PASS managed Harmony focus fault: current driver stops, replacement driver keeps its own lease");
                }finally{
                    failFps=failIdle=false;foreach(var accessor in accessors)Hooks.Unpatch(accessor,HarmonyPatchType.Prefix,Hooks.Id);
                }
            }finally{
                foreach(var target in new[]{update,AccessTools.Method(typeof(NetHostGameService),"Update"),AccessTools.Method(typeof(NetClientGameService),"Update")})
                    Hooks.Unpatch(target,HarmonyPatchType.All,Hooks.Id);
            }
        }finally{
            for(int i=0;i<fields.Length;i++)fields[i].SetValue(null,saved[i]);connected.SetValue(transport,was);Hooks.Unpatch(frames,HarmonyPatchType.Prefix,Hooks.Id);
        }
        Console.WriteLine("PASS production phase gate with synthetic frame getter: early/late share ONE whole service update, foreign thread and teardown recursion blocked, Harmony fault injection no late retry, next frame eligible, unrelated/detached native fallback unchanged");
    }
    static Queue<ENetServiceData?> serviceFixture=new();
    static bool SyntheticServiceBoundary(out ENetServiceData? output,ref bool __result)
    {
        output=serviceFixture.Dequeue();__result=output.HasValue;return false;
    }
    static void ClientScopeResetTest(ENetClient native)
    {
        var finalizer=AccessTools.Method(typeof(ClientPump),"Finalizer");
        AccessTools.Field(typeof(ClientPump),"owner").SetValue(null,native);
        AccessTools.Field(typeof(ClientPump),"scope").SetValue(null,native);
        AccessTools.Field(typeof(ClientPump),"depth").SetValue(null,1);
        try{
            object?[] enter=[native,false];
            Check(!(bool)AccessTools.Method(typeof(ClientPump),"Prefix").Invoke(null,enter)! && !(bool)enter[1]!,"reentrant client update admitted");
            ClientPump.Reset(); // A real disconnect can call Reset from inside a native callback.
            object?[] poll=[null,null,native];
            Check(!(bool)AccessTools.Method(typeof(ClientPump),"Poll").Invoke(null,poll)! && poll[1]==null,"departed client fell through to native TryService");
        }finally{finalizer.Invoke(null,[native,true]);ClientPump.Reset();}
        Check((int)AccessTools.Field(typeof(ClientPump),"depth").GetValue(null)! ==0 && AccessTools.Field(typeof(ClientPump),"scope").GetValue(null)==null,"client finalizer retained old scope");
        Console.WriteLine("PASS production client scope: reentry suppressed; Reset during callback stops old loop BEFORE native service; finalizer releases scope");
    }
    static void TransportPatchTests()
    {
        var types=new[]{typeof(ClientPump),typeof(OutboundBatch),typeof(AdmissionHostUpdate),typeof(HostBackgroundFocus),typeof(ServiceUpdatePhase)};
        var targets=new[]{AccessTools.Method(typeof(ENetClient),"Update"),AccessTools.Method(typeof(ENetClient),"SendMessageToHost"),
            AccessTools.Method(typeof(ENetHost),"SendMessageToClient"),AccessTools.Method(typeof(ENetHost),"Update"),AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.NBackgroundModeHandler),"_Notification"),
            AccessTools.Method(typeof(NetHostGameService),"Update"),AccessTools.Method(typeof(NetClientGameService),"Update")};
        try{
            foreach(var type in types)Hooks.CreateClassProcessor(type).Patch();
            var il=PatchProcessor.GetCurrentInstructions(targets[0]);
            Check(il.Count(i=>i.Calls(AccessTools.Method(typeof(ClientPump),"Poll")))==1,"native loop not patched before dequeue");
            foreach(var method in targets)Check(Harmony.GetPatchInfo(method).Owners.Contains(Hooks.Id),"missing native patch "+method.Name);
            // A mismatched/native-modified loop is returned untouched by the existing safe transpiler.
            var empty=new[]{new CodeInstruction(System.Reflection.Emit.OpCodes.Ret)};
            var result=(IEnumerable<CodeInstruction>)AccessTools.Method(typeof(ClientPump),"Transpiler").Invoke(null,[empty])!;
            Check(result.Single().opcode==System.Reflection.Emit.OpCodes.Ret,"unsupported loop guessed");
        }finally{foreach(var target in targets)Hooks.Unpatch(target,HarmonyPatchType.All,Hooks.Id);}
        Console.WriteLine("PASS real assembly Harmony bindings: host/client transport and service Update, send Prefix/Postfix/Finalizer and focus Prefix/Finalizer; original TryService replaced once; unsupported loop unchanged");
    }
    static void TransportAllocationTests()
    {
        TransportMetrics metrics=default;ReceiveBudget budget=default;BackgroundPollLease lease=default;
        var state=new BackgroundEngineState(144,true);EarlyTransportGate gate=default;long tick=0;ulong frame=0;
        int Run(int count){int reports=0;for(int i=0;i<count;i++){
            tick+=NetTicks(16);frame++;if(gate.Enter(frame))gate.Exit();state=lease.Step(true,state);
            budget.Begin(frame,tick);if(budget.TryHostPoll(tick))budget.Count(64);budget.Pause(tick+10);
            metrics.Poll(tick,tick+10,true,64);metrics.Dispatched(tick+10,tick+20);metrics.Sent(tick,tick+5,64,false);
            metrics.Flushed(tick,tick+10,tick+20);metrics.Slice(false,budget.Recovering);if(metrics.Roll(tick,out _))reports++;
        }return reports;}
        Run(20000);long before=GC.GetAllocatedBytesForCurrentThread();int reports=Run(20000);long allocated=GC.GetAllocatedBytesForCurrentThread()-before;
        Console.WriteLine($"MEASURE warmed synthetic hot-path n=20000 managedAllocatedBytes={allocated} windows={reports}; excludes native/deferred-call marshalling and report formatting/console");
        Check(allocated==0 && reports==32,"hot-path allocation or rollover cadence");
        Console.WriteLine("PASS zero-allocation policy, budgets and aggregate measurements, including rollovers");
    }
}
