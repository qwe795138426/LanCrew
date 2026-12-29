using HarmonyLib;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Sts2LanCoop.Core;

static partial class Tests
{
    delegate bool ReadLine(out (ulong Id,string Text,bool Relay) message);
    static void Measure(string name,int iterations,Action work){
        for(int i=0;i<5;i++)work();
        long held=GC.GetTotalMemory(true);
        long allocated=GC.GetAllocatedBytesForCurrentThread();
        var start=Stopwatch.GetTimestamp();
        for(int i=0;i<iterations;i++)work();
        double ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
        long after=GC.GetTotalMemory(true);
        Console.WriteLine($"PERF {name} n={iterations} total_ms={ms:F2} us/op={ms*1000/iterations:F2} B/op={bytes/iterations} live_before={held} live_after={after} delta={after-held}");
    }
    static void RuntimeTests(){
        HudTests();
        Test("traffic limits, peer churn, trust boundary and stale queues",catalog=>{
            var traffic=Field<object>("traffic");
            T Bind<T>(string method) where T:Delegate=>AccessTools.Method(traffic.GetType(),method).CreateDelegate<T>(traffic);
            var receive=Bind<Func<ulong,bool,ReadOnlyMemory<byte>,bool>>("Receive");
            var read=Bind<ReadLine>("Read");var relay=Bind<Func<ulong,long,bool>>("CanRelay");
            var record=Bind<Action<ulong,string,long>>("Record");var live=Bind<Func<long,KeyValuePair<ulong,(string Text,long At)>[]>>("Live");
            byte[] payload=Encoding.UTF8.GetBytes("\n\u202E 收到\r");
            Check(!receive(2,false,payload)&&!receive(1,false,new byte[421])&&!receive(1,false,ReadOnlyMemory<byte>.Empty),"invalid chat accepted");
            Check(receive(1,false,payload)&&read(out var msg)&&msg.Text=="收到"&&!msg.Relay,"chat sanitize");
            Check(Invoke<string>("Clean",new string('a',99)+"🦊").Length==99,"split surrogate");
            int accepted=0;Parallel.For(0,256,i=>{if(receive((ulong)i+2,true,payload))Interlocked.Increment(ref accepted);});
            Check(accepted==24,"queue overflow");while(read(out _)){}
            Check(relay(2,0)&&!relay(2,699)&&relay(2,700),"rate limit");
            record(3,"20 ms",0);record(2,"10 ms",1);
            Check(live(7999).First().Key==2&&live(8000).Length==1&&live(8001).Length==0,"sample expiry");
            int index=0;
            void Churn(){ulong id=(ulong)++index;long now=index*1000L;record(id,"12 ms",now);relay(id,now);receive(id,true,payload);read(out _);if(index%8==0)live(now);}
            for(int round=1;round<=3;round++)Measure("chat-net-"+round,100000,Churn);
            foreach(string name in new[]{"stats","sent"})Check(((IDictionary)AccessTools.Field(traffic.GetType(),name).GetValue(traffic)!).Count<=8,"unbounded "+name);
            var watched=Field<object>("watched");Invoke("End");SetField("watched",watched);
            receive(4,true,payload);Check(!ReferenceEquals(traffic,Field<object>("traffic")),"old session queue reused");
            var next=Field<object>("traffic");Check(!AccessTools.Method(next.GetType(),"Read").CreateDelegate<ReadLine>(next)(out _),"message crossed session");
        });
        Test("quick SL mismatch identifies the correct side",unused=>{
            string[] extra=["A","QuickSlAndRerollStart.MpSl.MpSlHelloMessage"], basic=["A"];
            foreach(var (client,host,side) in new[]{(extra,basic,"加入方"),(basic,extra,"房主")}){
                try{_ = new Sts2LanCoop.Core.NativeMessageMap(client,host);throw new Exception("accepted incompatible peer");}
                catch(InvalidDataException ex){Check(ex.Message.Contains(side),"wrong mismatch direction");}
            }
        });
        Test("HUD safe area, four corners and panel expansion",_=>{
            foreach(var (width,height) in new[]{(480,320),(800,480),(1280,720),(1920,1080),(3440,1440)})
            foreach(var (w,h) in new[]{(206,44),(400,430),(500,650)})
            for(int corner=0;corner<4;corner++){
                var (x,y,s)=Invoke<(float,float,float)>("HudRect",(float)width,(float)height,(float)w,(float)h,corner);
                if(corner==0)Check(y>=height*.38f,"portrait overlap");
                Check(x>=0&&y>=127.99&&s>0&&s<=1&&x+w*s<=width&&y+h*s<=height-109.99,"invite or action strip overlap");
            }
        });
        Test("serialized worker scans, cancellation and bounded summary cache",c=>{
            var scan=AccessTools.Method(PluginType,"ScanAsync").MakeGenericMethod(typeof(int));
            Task<int> Run(Func<int> work,CancellationToken token)=>(Task<int>)scan.Invoke(null,[work,token])!;
            using var started=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
            var main=Environment.CurrentManagedThreadId;
            var first=Run(()=>{started.Set();if(!release.Wait(5000))throw new TimeoutException();return Environment.CurrentManagedThreadId;},default);
            Check(started.Wait(3000),"scan failed to start");
            using var stop=new CancellationTokenSource();int executed=0;
            var queued=Enumerable.Range(0,100).Select(i=>Run(()=>Interlocked.Increment(ref executed),stop.Token)).ToArray();
            stop.Cancel();release.Set();Check(first.GetAwaiter().GetResult()!=main,"scan blocked caller");
            foreach(var task in queued)Fails<OperationCanceledException>(()=>task.GetAwaiter().GetResult());
            Check(executed==0&&Run(()=>1,default).GetAwaiter().GetResult()==1,"stale scan executed or gate leaked");
            var e=Save(c);for(int i=2;i<=48;i++)e=Save(c,i,e);
            Check(Floors(c,e).Length==12&&Field<IDictionary>("summaries").Count<=32,"summary cache grew");
            Run(()=>{Measure("floor-48",30,()=>Floors(c,e));return 0;},default).GetAwaiter().GetResult();
        });
        Test("continuous host SL allocation without prompts",c=>{
            ActiveEntry=Save(c);Invoke("NewSession");starts=confirms=0;
            for(int round=1;round<=3;round++)Measure("SL-"+round,500,()=>Decide().GetAwaiter().GetResult());
            Check(starts==1515&&confirms==0,"SL count or approval mismatch");
        });
    }
}
