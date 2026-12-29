using System.Reflection;
using System.Runtime.CompilerServices;
using System.Collections;
using HarmonyLib;
using LanCrew;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Entities.Multiplayer;

static partial class Tests
{
    public class NetworkServiceBoundary:DispatchProxy
    {
        internal ConnectionStats? Current;
        internal bool Online=true;
        internal int Operations;
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            if(method!.Name=="get_IsConnected")return Online;
            if(method.Name=="GetStatsForPeer")return Current?.PeerId==(ulong)args![0]!?Current:null;
            Operations++;throw new InvalidOperationException("Unexpected network operation: "+method.Name);
        }
    }
    static ConnectionStats NetStats(ulong id,float rtt,float loss,ulong? received){
        var stats=(ConnectionStats)RuntimeHelpers.GetUninitializedObject(typeof(ConnectionStats));
        AccessTools.Property(typeof(ConnectionStats),"PeerId").SetValue(stats,id);
        SetNetStats(stats,rtt,loss,received);return stats;
    }
    static void SetNetStats(ConnectionStats stats,float rtt,float loss,ulong? received){
        AccessTools.Property(typeof(ConnectionStats),"PingMsec").SetValue(stats,rtt);
        AccessTools.Property(typeof(ConnectionStats),"PacketLoss").SetValue(stats,loss);
        AccessTools.Property(typeof(ConnectionStats),"LastReceivedTime").SetValue(stats,received);
    }
    static void NetworkDiagnosticsTests(){
        Test("net isolated replies separated by renewed silence cannot complete recovery",_=>{
            var health=new NetworkHealth();
            health.Observe(40,0,0,true);
            long now=8000;
            health.Observe(40,0,now,true);
            foreach(int gap in new[]{7999,3001,4500,7000}){
                health.Observe(40,0,now+gap-1,false);
                Check(health.View(now+gap-1).Phase==NetworkPhase.Silent,"loss event hid silence");
                now+=gap;
                health.Observe(40,0,now,true);
                Console.WriteLine($"isolated reply gap={gap}ms phase={health.View(now).Phase}");
                Check(health.View(now).Phase==NetworkPhase.Recovering,"one isolated receipt after renewed silence showed healthy");
            }
            health.Observe(40,0,now+999,true);
            Check(health.View(now+999).Phase==NetworkPhase.Recovering,"short pair skipped spacing");
            health.Observe(40,0,now+1000,true);
            Check(health.View(now+1000).Phase==NetworkPhase.Healthy,"continuous receipts failed to recover");
            health.Disconnect();health.Observe(40,0,now+2000,true);
            Check(health.View(now+2000).Phase==NetworkPhase.Disconnected,"late reply undid disconnect");
        });
        Test("net silence 3s, expiry 8s, loss cannot renew heartbeat, two spaced recovery receipts",_=>{
            var health=new NetworkHealth();
            health.Observe(double.NaN,double.NaN,0,true);Check(health.Count==0 && health.View(0).Phase==NetworkPhase.Waiting,"invalid sample");
            health.Observe(50,0,100,true);
            Check(health.View(3099).Phase==NetworkPhase.Healthy && health.View(3100).Phase==NetworkPhase.Silent,"silence boundary");
            Check(health.View(8099).Phase==NetworkPhase.Silent && health.View(8100).Phase==NetworkPhase.Stale,"expiry boundary");
            health.Observe(50,.2,8100,false);Check(health.Quality.At==100 && health.View(8100).Phase==NetworkPhase.Stale,"loss faked liveness");
            health.Observe(50,0,8101,true);Check(health.View(8101).Phase==NetworkPhase.Recovering,"single response faked recovery");
            health.Observe(50,0,9100,true);Check(health.View(9100).Phase==NetworkPhase.Recovering,"early second response");
            health.Observe(50,0,9101,true);Check(health.View(9101).Phase==NetworkPhase.Healthy,"recovery never released");
            health.Observe(900,.8,10,true);Check(health.Quality.At==9101,"backwards sample");
            health.Observe(50,0,17101,true);Check(health.View(17101).Phase==NetworkPhase.Recovering,"resume after long stall");
            health.Disconnect();health.Observe(1,0,18101,true);Check(health.View(18101).Phase==NetworkPhase.Disconnected,"late response revived native disconnect");
        });
        Test("net silent teammate caps SL backlog before expiry; loss-only cannot restore fast pace",_=>{
            var traffic=new Plugin.Traffic();var pacer=new TransferPacer();HashSet<ulong> peers=[1,2,3];
            int Limit(long now)=>pacer.Next(traffic.Slowest(peers,now),peers.Count-1);
            foreach(ulong id in new[]{2UL,3UL}){
                traffic.Observe(id,30,0,0,true);traffic.Observe(id,30,0,100,true);
            }
            for(int i=0;i<16;i++)Limit(100+i*16);
            Check(Limit(3099)==6,"healthy rate reduced before silence");
            for(int now=3100;now<8080;now+=16){
                traffic.Observe(2,30,0,now,true);
                if(now==3100)traffic.Observe(3,30,.01,now,false);
                Check(traffic.Snapshot(now,3)?.Phase==NetworkPhase.Silent && Limit(now)==2,
                    "silent peer retained fast SL chunk rate");
            }
            traffic.Observe(3,30,.2,8090,false);
            Check(Limit(8090)==1,"silence relaxed a stricter loss limit");
            traffic.Observe(3,30,0,8091,true);
            Check(Limit(8091)==1 && Limit(8107)==1 && Limit(8123)==1 && Limit(8139)==2,"recovery bypassed gradual ramp");
        });
        Test("net transient loss vs sustained delay/jitter/loss; elapsed time alone is not persistence",_=>{
            var burst=new NetworkHealth();burst.Observe(50,0,0,true);burst.Observe(50,.15,1000,false);
            Check(burst.View(1000).Phase==NetworkPhase.Transient && burst.View(1000).Issue==NetworkIssue.Loss,"burst classification");
            burst.Observe(50,0,2000,true);Check(burst.View(2000).Phase==NetworkPhase.Recovering,"burst did not recheck");
            burst.Observe(50,0,3000,true);Check(burst.View(3000).Phase==NetworkPhase.Healthy,"burst stuck");
            foreach(var (rtt,loss,issue) in new[]{(400d,0d,NetworkIssue.Delay),(50d,.2,NetworkIssue.Loss)}){
                var sustained=new NetworkHealth();
                for(int i=0;i<=4;i++){
                    sustained.Observe(rtt,loss,i*1000,true);
                    Check(sustained.View(i*1000).Phase==(i==4?NetworkPhase.Persistent:NetworkPhase.Transient),"persistence boundary");
                }
                Check(sustained.View(4000).Issue.HasFlag(issue),"wrong symptom");
            }
            var jitter=new NetworkHealth();jitter.Observe(20,0,0,true);jitter.Observe(80,0,1000,true);
            Check(jitter.View(1000).Issue==NetworkIssue.Jitter,"jitter not distinguished");
            var lone=new NetworkHealth();lone.Observe(500,0,0,true);Check(lone.View(5000).Phase==NetworkPhase.Silent,"clock alone created persistence");
            var noHeartbeat=new NetworkHealth();noHeartbeat.Observe(50,.2,0,false);
            Check(!noHeartbeat.Quality.Fresh(0) && noHeartbeat.View(8000).Phase==NetworkPhase.Stale,"loss-only expiry");
        });
        Test("net loss-only 9s, 3s high RTT cadence and spaced normal recovery",_=>{
            var lossOnly=new NetworkHealth();
            for(int second=0;second<=9;second++){
                lossOnly.Observe(50,.2,second*1000,false);
                Check(lossOnly.LossAt==second*1000 && lossOnly.Quality.Rtt==null,"loss and heartbeat clocks conflated");
                if(second>=8)Check(lossOnly.View(second*1000).Phase==NetworkPhase.Stale,"repeated loss prevented expiry");
            }
            var report=TunnelDiagnostics.Describe(1234,null,1234,1,0,lossOnly.View(9000));
            Check(report.Contains("暂无有效心跳") && report.Contains("丢包事件不代表响应") && !report.Contains("现有心跳"),"FRP invented heartbeat");
            lossOnly.Observe(50,0,10000,true);Check(lossOnly.View(10000).Phase==NetworkPhase.Recovering,"loss-only one receipt revived");
            lossOnly.Observe(50,0,13000,true);Check(lossOnly.View(13000).Phase==NetworkPhase.Healthy,"3s spaced recovery stuck");
            var slow=new NetworkHealth();
            foreach(long time in new[]{0L,3000,6000})slow.Observe(400,0,time,true);
            Check(slow.View(6000).Phase==NetworkPhase.Persistent && slow.View(6000).Issue==NetworkIssue.Delay,"3s RTT cadence reset sustained anomaly");
            slow.Observe(50,0,15000,true);Check(slow.View(15000).Phase==NetworkPhase.Recovering,"stale resumption skipped recheck");
            slow.Observe(50,0,18000,true);Check(slow.View(18000).Phase==NetworkPhase.Healthy,"spaced normal receipts not recovered");
            var burst=new NetworkHealth();burst.Observe(50,0,0,true);burst.Observe(50,.2,1000,false);
            burst.Observe(50,0,3000,true);Check(burst.View(3000).Phase==NetworkPhase.Recovering,"burst skipped recheck");
            burst.Observe(50,0,6000,true);Check(burst.View(6000).Phase==NetworkPhase.Healthy,"silence boundary blocked recovery");
            burst.Observe(50,.2,7000,true);Check(burst.View(7000).Phase==NetworkPhase.Transient,"normal receipts failed to break anomaly streak");
        });
        Test("net fixed history, same-second peaks, missing intervals and graph projection",_=>{
            var h=new NetworkHealth();h.Observe(30,0,100,true);h.Observe(500,.2,900,true);h.Observe(50,0,950,true);
            Span<NetworkPoint> points=stackalloc NetworkPoint[NetworkHealth.Capacity];
            Check(h.CopyHistory(points,999)==1 && points[0]==new NetworkPoint(0,500,.2),"bucket peaks");
            h.Observe(50,.1,2000,false);Check(h.CopyHistory(points,2000)==2 && points[1].Rtt==null,"loss invented RTT");
            Check(!NetworkGraph.Connect(points[0],points[1]),"joined missing sample");
            Check(NetworkGraph.Connect(new(1000,20,0),new(2000,40,0)) && !NetworkGraph.Connect(new(1000,20,0),new(3000,40,0)),"gap bridge");
            Check(NetworkGraph.RttY(500,64)==NetworkGraph.RttY(60000,64) && NetworkGraph.RttY(0,64)==63,"graph cap");
            var spike=NetworkGraph.Range([new(0,101,0),new(1000,969,0),new(2000,2259.3,.92),new(3000,null,1)]);
            Check(spike==(2500,2259.3) && NetworkGraph.RttY(969,64,spike.Limit)>NetworkGraph.RttY(2259.3,64,spike.Limit),"network peaks collapsed");
            Check(NetworkGraph.Range([new(0,null,1),new(1000,double.NaN,0)]).Peak==null && NetworkGraph.Range([new(0,99,0)])==(500,99d),"expired peak retained");
            Check(NetworkGraph.TimeX(0,59000,412)==1 && NetworkGraph.TimeX(59000,59000,412)==411,"time axis");
            for(int i=1;i<=200000;i++)h.Observe(35,0,i*20L+2000,true);
            Check(h.Count==60 && h.CopyHistory(points,4002000)==60,"history unbounded");
            Check(h.CopyHistory(points,4062000)==0,"expired history visible");
        });
        Test("net real native heartbeat receipts feed the monitor without synthetic liveness",_=>{
            var log=AccessTools.Method(typeof(MegaCrit.Sts2.Core.Logging.Logger),"GetIsRunningFromGodotEditor");
            Hooks.Patch(log,prefix:new HarmonyMethod(typeof(Tests),nameof(OutsideEditor)));
            var callbacks=new[]{"OnHeartbeatReceived","OnPacketLost"}.Select(name=>AccessTools.Method(typeof(ConnectionStats),name)).ToArray();
            try {
                // Verify actual Harmony state binding with production handlers; the absent HUD keeps engine access inert.
                foreach(var callback in callbacks)Hooks.Patch(callback,prefix:new HarmonyMethod(typeof(Plugin),"SampleBefore"),postfix:new HarmonyMethod(typeof(Plugin),"Sample"));
                var native=new ConnectionStats(2);var traffic=new Plugin.Traffic();
                var service=DispatchProxy.Create<INetGameService,NetworkServiceBoundary>();((NetworkServiceBoundary)(object)service).Current=native;
                var request=native.GenerateHeartbeat(1000);
                var response=new MegaCrit.Sts2.Core.Multiplayer.Messages.HeartbeatResponseMessage{counter=request.counter,isLoading=false};
                Plugin.SampleBefore(native,out var before);native.OnHeartbeatReceived(response,1050);traffic.ObserveNative(service,native,1050,true,before);
                Console.WriteLine($"NATIVE SAMPLE last={native.LastReceivedTime} rtt={native.PingMsec} loss={native.PacketLoss} phase={traffic.Snapshot(1050,2)?.Phase}");
                Check(native.LastReceivedTime==1050 && native.PingMsec>0 && traffic.Snapshot(1050,2)?.Quality.Rtt==native.PingMsec,"native response not observed");
                traffic.ObserveNative(service,native,9050,true,native.LastReceivedTime);Check(traffic.Snapshot(9050,2)?.Phase==NetworkPhase.Stale,"same native receipt reused");
                AccessTools.Method(typeof(ConnectionStats),"OnPacketLost").Invoke(native,null);traffic.ObserveNative(service,native,9100,false,native.LastReceivedTime);
                Check(traffic.Snapshot(9100,2)?.Quality.At==1050,"native lost packet renewed heartbeat");
                var next=native.GenerateHeartbeat(9200);
                Plugin.SampleBefore(native,out before);native.OnHeartbeatReceived(new(){counter=next.counter},9250);traffic.ObserveNative(service,native,9250,true,before);
                Check(traffic.Snapshot(9250,2)?.Quality.At==9250,"second native response ignored");
                Console.WriteLine("PASS native ConnectionStats GenerateHeartbeat / OnHeartbeatReceived / OnPacketLost with actual production Harmony prefix/postfix registration, HUD absent, no socket");
            } finally { foreach(var callback in callbacks)Hooks.Unpatch(callback,HarmonyPatchType.All,Hooks.Id);Hooks.Unpatch(log,HarmonyPatchType.Prefix,Hooks.Id); }
        });
        Test("net pre-binding receipt, loss-only 9s and unchanged native callback stay stale until new receipts",_=>{
            var log=AccessTools.Method(typeof(MegaCrit.Sts2.Core.Logging.Logger),"GetIsRunningFromGodotEditor");
            Hooks.Patch(log,prefix:new HarmonyMethod(typeof(Tests),nameof(OutsideEditor)));
            try {
                var native=new ConnectionStats(2);
                var first=native.GenerateHeartbeat(1000);
                var response=new MegaCrit.Sts2.Core.Multiplayer.Messages.HeartbeatResponseMessage{counter=first.counter};
                native.OnHeartbeatReceived(response,1050); // Native receipt predates this monitor's binding.
                Check(native.LastReceivedTime==1050,"pre-binding native receipt missing");
                var traffic=new Plugin.Traffic();var service=DispatchProxy.Create<INetGameService,NetworkServiceBoundary>();
                var boundary=(NetworkServiceBoundary)(object)service;boundary.Current=native;
                for(int second=0;second<=9;second++){
                    Plugin.SampleBefore(native,out var prior);
                    AccessTools.Method(typeof(ConnectionStats),"OnPacketLost").Invoke(native,null);
                    traffic.ObserveNative(service,native,2000+second*1000,false,prior);
                }
                Check(traffic.Snapshot(11000,2)?.Phase==NetworkPhase.Stale && traffic.Snapshot(11000,2)?.Quality.Rtt==null,"loss-only bound old heartbeat");
                Plugin.SampleBefore(native,out var before);native.OnHeartbeatReceived(response,11050);
                Check(native.LastReceivedTime==before,"duplicate native callback changed receipt fixture");
                traffic.ObserveNative(service,native,11050,true,before);
                Check(traffic.Snapshot(11050,2)?.Phase==NetworkPhase.Stale && traffic.Snapshot(11050,2)?.Quality.Rtt==null,"old pre-binding receipt became new heartbeat");
                // Even a native receipt not previously seen by the monitor is not new in a duplicate callback.
                var hidden=new Plugin.Traffic();hidden.ObserveNative(service,native,11050,true,before);
                Check(hidden.Snapshot(11050,2)==null,"first duplicate callback bound cached liveness");
                foreach(ulong time in new[]{12000UL,15000UL}){
                    var request=native.GenerateHeartbeat(time);Plugin.SampleBefore(native,out before);
                    native.OnHeartbeatReceived(new(){counter=request.counter},time+50);
                    // Recovery controls supply a normal loss estimate; native receipt/RTT remain untouched.
                    AccessTools.Property(typeof(ConnectionStats),"PacketLoss").SetValue(native,0f);
                    traffic.ObserveNative(service,native,(long)time+50,true,before);
                    Check(traffic.Snapshot((long)time+50,2)?.Phase==(time==12000?NetworkPhase.Recovering:NetworkPhase.Healthy),"new native receipts skipped/stalled recheck");
                }
                Check(boundary.Operations==0,"receipt guard initiated network work");
                Console.WriteLine("PASS real native pre-binding receipt -> 9s only loss -> unchanged duplicate stays stale -> two new spaced receipts recover (normal loss estimate supplied by fixture); no socket");
            } finally {Hooks.Unpatch(log,HarmonyPatchType.Prefix,Hooks.Id);}
        });
        Test("net native sample ownership, duplicate receipt, actual disconnect and same-slot replacement",_=>{
            var service=DispatchProxy.Create<INetGameService,NetworkServiceBoundary>();var boundary=(NetworkServiceBoundary)(object)service;
            var sample=NetStats(2,50,0,10);boundary.Current=sample;
            Check(Plugin.CurrentSample(service,sample) && !Plugin.CurrentSample(service,NetStats(2,50,0,10)),"foreign source");
            var traffic=new Plugin.Traffic();traffic.ObserveNative(service,sample,100,true,null);traffic.ObserveNative(service,sample,9000,true,10);
            Check(traffic.Snapshot(9000,2)?.Phase==NetworkPhase.Stale,"duplicate native receipt renewed sample");
            SetNetStats(sample,50,0,20);traffic.ObserveNative(service,sample,9100,true,10);traffic.ObserveNative(service,sample,10100,true,20);
            Check(traffic.Snapshot(10100,2)?.Phase==NetworkPhase.Recovering,"duplicate native recovery");
            SetNetStats(sample,50,0,30);traffic.ObserveNative(service,sample,10101,true,20);
            Check(traffic.Snapshot(10101,2)?.Phase==NetworkPhase.Healthy,"new native receipt ignored");
            traffic.Disconnect(2,"native timeout",11000);SetNetStats(sample,1,0,40);traffic.ObserveNative(service,sample,11000,true,30);
            Check(traffic.Snapshot(11000,2)?.Phase==NetworkPhase.Disconnected,"native termination hidden");
            var replacement=NetStats(2,30,0,1);boundary.Current=replacement;
            Check(!Plugin.CurrentSample(service,sample),"late old slot callback");
            traffic.ObserveNative(service,replacement,12000,true,null);
            Span<NetworkPoint> history=stackalloc NetworkPoint[60];
            Check(traffic.History(history,12000,out var id)==1 && id==2 && traffic.Snapshot(12000,2)?.Phase==NetworkPhase.Healthy,"new peer inherited old history");
            boundary.Online=false;Check(!Plugin.CurrentSample(service,replacement),"offline service accepted");
            Check(!Plugin.CurrentSample(null,replacement) && boundary.Operations==0,"sampling changed native behavior");
            Check(new Plugin.Traffic().Snapshot(12000)==null,"room history leaked");
        });
        Test("net unsampled disconnect, same-slot replacement, stale native callbacks and live graph after 60s",_=>{
            var service=DispatchProxy.Create<INetGameService,NetworkServiceBoundary>();var boundary=(NetworkServiceBoundary)(object)service;
            var old=NetStats(2,50,0,null);boundary.Current=old;
            var traffic=new Plugin.Traffic();traffic.Expect([2,3]);traffic.Disconnect(2,"native before first receipt",0);
            boundary.Current=null;SetNetStats(old,30,0,1);traffic.ObserveNative(service,old,1000,true,null);
            Check(traffic.Snapshot(1000,2)?.Phase==NetworkPhase.Disconnected,"departed unsampled source revived");
            traffic.Observe(3,40,0,61000,true);
            Span<NetworkPoint> points=stackalloc NetworkPoint[60];
            Check(traffic.History(points,61000,out var peer)==1 && peer==3 && traffic.Snapshot(61000)?.Phase==NetworkPhase.Healthy,"departed slot blanked online graph after 60s");
            Check(traffic.Summary(61000).text.Contains("流畅") && traffic.Live(61000).All(p=>p.Key!=2),"old disconnect notice never expired");
            var replacement=NetStats(2,30,0,1);boundary.Current=replacement;
            traffic.ObserveNative(service,replacement,62000,true,null);
            Check(traffic.Snapshot(62000,2)?.Phase==NetworkPhase.Healthy,"replacement inherited unsampled tombstone");
            SetNetStats(old,900,.5f,2);traffic.ObserveNative(service,old,63000,true,1);
            Check(traffic.Snapshot(63000,2)?.Quality.Rtt==30,"old instance replaced current monitor");
            traffic.Disconnect(2,"native replacement gone",64000);SetNetStats(replacement,1,0,2);
            traffic.ObserveNative(service,replacement,65000,true,1);
            Check(traffic.Snapshot(65000,2)?.Phase==NetworkPhase.Disconnected,"late same-instance receipt revived disconnect");
            Check(traffic.Summary(65000).text=="已断开（原生）" && traffic.History(points,65000,out peer)>0 && peer==3,"disconnect notice and live graph not independent");
            Check(boundary.Operations==0,"monitor performed a network operation");
        });
        Test("net full table reclaims departed peers for first-sample disconnect, preserving live curve",_=>{
            Span<NetworkPoint> points=stackalloc NetworkPoint[60];
            foreach(bool expect in new[]{false,true}){
                var traffic=new Plugin.Traffic();traffic.Observe(3,40,0,20000,true);
                for(ulong id=10;id<17;id++)traffic.Disconnect(id,"expired native notice",0);
                Check(((IDictionary)AccessTools.Field(typeof(Plugin.Traffic),"links").GetValue(traffic)!).Count==8 && traffic.Summary(20000).text.Contains("流畅"),"table not full or notices not expired");
                if(expect){traffic.Expect([2,3]);Check(traffic.Snapshot(20000,2)?.Phase==NetworkPhase.Waiting,"roster could not recycle departed slot");}
                traffic.Disconnect(2,"new native disconnect before first receipt",20000);
                Check(traffic.Snapshot(20000,2)?.Phase==NetworkPhase.Disconnected && traffic.Summary(20000).text=="已断开（原生）","full table hid native disconnect");
                Check(traffic.Live(20000).Any(p=>p.Key==2 && p.Value.Text.Contains("new native disconnect")) && traffic.History(points,20000,out var peer)==1 && peer==3 && points[0].Rtt==40,"new notice or online curve lost");
                Check(traffic.Summary(35000).text=="样本过期","recent disconnect notice did not expire");
                foreach(var name in new[]{"links","sources","causes","heartbeats"})
                    Check(((IDictionary)AccessTools.Field(typeof(Plugin.Traffic),name).GetValue(traffic)!).Count<=8,"full-table bound exceeded: "+name);
            }
        });
        Test("net worst-peer expiry, disconnect retention and bounded peer churn",_=>{
            var traffic=new Plugin.Traffic();traffic.Expect([2,3]);traffic.Observe(2,30,0,0,true);
            Check(traffic.Summary(0).text=="待采样","missing peer masked by healthy peer");
            traffic.Observe(3,20,0,8000,true);
            Check(traffic.Summary(8000).text=="样本过期","healthy peer masked stale peer");
            traffic.Disconnect(3,"native",8000);Check(traffic.Summary(8000).text=="已断开（原生）","sample masked native disconnect");
            for(ulong id=4;id<10004;id++)traffic.Observe(id,30,0,(long)id*9000,true);
            Check(traffic.Live(90027000).Length<=8,"unbounded peer list");
            foreach(var name in new[]{"links","sources","causes","heartbeats"})
                Check(((IDictionary)AccessTools.Field(typeof(Plugin.Traffic),name).GetValue(traffic)!).Count<=8,"unbounded "+name);
        });
        Test("net FRP configuration-only diagnosis, cumulative counters and native cause privacy",_=>{
            var h=new NetworkHealth();h.Observe(30,0,0,true);
            var report=TunnelDiagnostics.Describe(1234,"private.invalid:65001",1235,2,9,h.View(8000),3,4);
            foreach(var expected in new[]{"不符","UDP 65001 → 本机 1234","累计","不代表当前仍在线","样本过期","不是链路丢包率","不能归因","未验证"})Check(report.Contains(expected),"missing diagnostic: "+expected);
            Check(!report.Contains("private.invalid"),"address disclosure");
            Check(TunnelDiagnostics.Describe(1234,"bad.invalid:0",null,0,0).Contains("无效"),"invalid invitation");
            foreach(var reason in Enum.GetValues<NetError>())foreach(bool self in new[]{false,true}){
                var error=MarkedNativeError(reason,self);
                var description=NetworkDiagnosis.Describe(error,h.View(8000));
                Check(!description.Contains("secret") && description.Length>10,"native reason leaked or empty");
                string? shown=null;var original=Console.Out;using var output=new StringWriter();
                try{Console.SetOut(output);NetworkDiagnosis.ReportJoinFailure(error,text=>shown=text);}
                finally{Console.SetOut(original);}
                Check(shown=="连接失败："+NetworkDiagnosis.Describe(error) && output.ToString().Contains(shown),"join-failure presenter missed classification");
                Check(!shown!.Contains("secret") && !output.ToString().Contains("secret"),"actual failure prompt/log leaked native debug marker");
                if(!self && reason is NetError.Timeout or NetError.NoInternet or NetError.UnknownNetworkError)
                    Check(description.Contains("样本过期") && description.Contains("不能据此定位"),"network cause lacks uncertainty");
                if(reason==NetError.StateDivergence)Check(description.Contains("状态失步"),"divergence classified as link");
                if(reason==NetError.Kicked)Check(description.Contains("移出房间"),"kick classified as loss");
            }
            Console.WriteLine("PASS real NetErrorInfo boxed write/read verified for every native reason; production join-failure prompt AND log contain only classified advice");
            Check(NetworkDiagnosis.Describe(new(NetError.Quit,false)).Contains("正常离房"),"quit");
            Check(NetworkDiagnosis.Describe(new(NetError.Timeout,true)).Contains("主动"),"self timeout");
        });
        Test("net admission response boundary uses safe local categories without retaining remote text",_=>{
            const string marker="secret.invalid:65500 token=secret";
            var valid=AdmissionWire.Encode(new(){Session="fixture",NativeMessages=["A"]});
            Check(NetworkDiagnosis.ReadAdmission(valid).Session=="fixture","valid admission response changed");
            foreach(var packet in new[]{AdmissionWire.Encode(new(){Error=marker}),AdmissionWire.Encode(new(){CrewVersion=marker}),
                AdmissionWire.Encode(new(){Operation="reserve",Error=marker}),AdmissionWire.Magic.Concat(System.Text.Encoding.UTF8.GetBytes("{\""+marker+"\":" )).ToArray()}){
                try{NetworkDiagnosis.ReadAdmission(packet);throw new Exception("untrusted response accepted");}
                catch(AdmissionRequestException error){
                    Check(error.InnerException==null && !error.ToString().Contains("secret") && error.Message.Contains("手动重试"),"unsafe remote text retained by boundary exception");
                }
            }
        });
        SyncResponseBoundaryTests();
        Test("net join-failure fallback survives diagnosis/log exceptions without leaking markers",_=>{
            var diagnosis=AccessTools.Method(typeof(NetworkDiagnosis),"Describe");var original=Console.Out;
            foreach(int fault in new[]{1,2}){
                using var output=fault==2?new FailingNetworkLog():new StringWriter();string? shown=null;
                if(fault==1)Hooks.Patch(diagnosis,prefix:new HarmonyMethod(typeof(Tests),nameof(FailNetworkDiagnosis)));
                try{Console.SetOut(output);NetworkDiagnosis.ReportJoinFailure(MarkedNativeError(NetError.InvalidHandshake),s=>shown=s);}
                finally{Console.SetOut(original);if(fault==1)Hooks.Unpatch(diagnosis,HarmonyPatchType.Prefix,Hooks.Id);}
                Check(shown?.StartsWith("连接失败：")==true && !shown.Contains("secret") && !output.ToString().Contains("secret"),"failure reporting leaked/skipped safe fallback");
            }
        });
        HudTests();
        NetworkNativeDisconnect();
        var link=new NetworkHealth();long now=0;
        Measure("net-observe-fixed-history",200000,()=>link.Observe(40,0,now+=1000,true));
        var t=new Plugin.Traffic();for(ulong id=2;id<=4;id++)t.Observe(id,40,0,now,true);
        var buffer=new NetworkPoint[60];
        Measure("net-three-peer-HUD-snapshot-history",20000,()=>{t.Summary(now);t.Live(now);t.History(buffer,now,out _);});
        Console.WriteLine("PASS net all; managed fixtures only, no engine rendering, external network, real game or FRP");
    }
    static NetErrorInfo MarkedNativeError(NetError reason,bool self=false){
        const string marker="secret.invalid:65500 token=secret";
        object boxed=new NetErrorInfo(reason,self);
        var field=AccessTools.Field(typeof(NetErrorInfo),"_debugReason");field.SetValue(boxed,marker);
        var error=(NetErrorInfo)boxed;
        Check(typeof(NetErrorInfo).IsValueType && (string?)field.GetValue(error)==marker,"native privacy marker was not actually written");
        return error;
    }
    static bool FailNetworkDiagnosis()=>throw new IOException("secret.invalid:65500 diagnostic failed");
    sealed class FailingNetworkLog:StringWriter {
        public override void WriteLine(string? value){
            if(value?.StartsWith("[LanCrew Net] ")==true)throw new IOException("secret.invalid:65500 log failed");
            base.WriteLine(value);
        }
    }
    static int networkLostCallbacks;
    static bool CountNetworkLost(){networkLostCallbacks++;return false;}
    static void NetworkNativeDisconnect(){
        foreach(var (fault,full) in new[]{(0,false),(1,false),(2,false),(0,true)})
        Test($"net native disconnect once; advisory fault={fault}; full departed history={full}",_=>{
            var log=AccessTools.Method(typeof(MegaCrit.Sts2.Core.Logging.Logger),"GetIsRunningFromGodotEditor");
            var version=AccessTools.Method(typeof(PeerVersionInfo),"LocalDefault");var lost=AccessTools.Method(PluginType,"Lost");
            Hooks.Patch(log,prefix:new HarmonyMethod(typeof(Tests),nameof(OutsideEditor)));
            Hooks.Patch(version,prefix:new HarmonyMethod(typeof(Tests),nameof(TestPeerVersion)));
            // Only save/scene decision body is replaced; production Watch subscription, diagnostics,
            // native ENet disconnect, service roster and duplicate protection all execute.
            Hooks.Patch(lost,prefix:new HarmonyMethod(typeof(Tests),nameof(CountNetworkLost)));
            var previous=Field<object>("traffic");var original=Console.Out;
            using var output=fault==2?new FailingNetworkLog():new StringWriter();
            var diagnosis=AccessTools.Method(typeof(NetworkDiagnosis),"Describe");
            if(fault==1)Hooks.Patch(diagnosis,prefix:new HarmonyMethod(typeof(Tests),nameof(FailNetworkDiagnosis)));
            try {
                var host=GameBuild.Host();var transport=new MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetHost(host);
                AccessTools.Field(typeof(NetHostGameService),"_netHost").SetValue(host,transport);
                AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[host]);
                AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);
                AdmissionTransport.Reset();var peer=AddPeer(host,2);
                var traffic=new Plugin.Traffic();SetField("traffic",traffic);Plugin.Watch(host);networkLostCallbacks=0;
                if(full){
                    AddPeer(host,3);traffic.Observe(3,40,0,Environment.TickCount64,true);
                    for(ulong id=10;id<17;id++)traffic.Disconnect(id,"expired native notice",Environment.TickCount64-16000);
                    Check(traffic.Summary(Environment.TickCount64).text.Contains("流畅"),"old notices not expired");
                    traffic.Expect([2,3]);
                    Check(traffic.Snapshot(Environment.TickCount64,2)?.Quality.Rtt==null,"new peer already sampled");
                }else{
                    traffic.Observe(2,30,.2,Environment.TickCount64,true);
                    Check(traffic.Snapshot(Environment.TickCount64,2)?.Phase==NetworkPhase.Transient,"fixture not transient");
                }
                Console.SetOut(output);
                NativePeerCleanup.Disconnected(transport,peer);NativePeerCleanup.Disconnected(transport,peer);
                Console.SetOut(original);
                Check(!output.ToString().Contains("secret"),"advisory failure leaked debug/exception text");
                Check(networkLostCallbacks==1 && transport.ConnectedPeerIds.SequenceEqual(full?new ulong[]{3}:[]) && traffic.Snapshot(Environment.TickCount64,2)?.Phase==NetworkPhase.Disconnected,"native disconnect delayed, duplicated or hidden");
                if(full){
                    Span<NetworkPoint> points=stackalloc NetworkPoint[60];
                    Check(traffic.Summary(Environment.TickCount64).text=="已断开（原生）" && traffic.History(points,Environment.TickCount64,out var id)==1 && id==3,"full-table native disconnect lost notice or online curve");
                }
            } finally {
                Console.SetOut(original);if(fault==1)Hooks.Unpatch(diagnosis,HarmonyPatchType.Prefix,Hooks.Id);
                Invoke("Unwatch");SetField("traffic",previous);
                AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[false]);
                AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[null]);AdmissionTransport.Reset();
                foreach(var method in new[]{log,version,lost})Hooks.Unpatch(method,HarmonyPatchType.Prefix,Hooks.Id);
            }
        });
    }
    static void NetworkApi(){
        foreach(var type in new[]{typeof(ConnectionStats),typeof(INetGameService),typeof(NetHostGameService),typeof(NetClientGameService),typeof(NetErrorInfo),typeof(NetQualityTracker),typeof(MegaCrit.Sts2.Core.Multiplayer.Messages.HeartbeatResponseMessage),typeof(MegaCrit.Sts2.Core.Multiplayer.Messages.HeartbeatRequestMessage)}){
            Console.WriteLine("TYPE "+type.FullName);
            foreach(var member in type.GetMembers(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.DeclaredOnly))Console.WriteLine(member);
        }
        Console.WriteLine("NetError: "+string.Join(", ",Enum.GetNames<NetError>()));
    }
}
