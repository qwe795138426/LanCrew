using LanCrew;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using System.Diagnostics;

static partial class Tests
{
    static void ReloadTests()
    {
        Test("SL guest opt-in, desync, per-operation approval, stale requester and policy change",c=>{
            Invoke("NewSession");ActiveEntry=Save(c);starts=confirms=0;
            void Policy(string json)=>SetField("options",Invoke<object>("ParseOptions",json));
            int denied=0;bool current=true;
            Task AskPeer()=>Plugin.RequestPeerReload(new("二号",()=>{if(!current)throw new IOException("队友已变化");},()=>denied++));
            void RunPeer()=>AskPeer().GetAwaiter().GetResult();
            Policy("{}");answer=Task.FromResult(false);RunPeer();
            Check(confirms==1 && starts==0 && denied==1,"default was not manual");
            Policy("{\"AllowPeerReload\":true}");RunPeer();
            Check(confirms==1 && starts==1,"trusted guest not direct");
            Trusted=false;RunPeer();Trusted=true;
            Check(confirms==2 && starts==1 && denied==2,"desync guest bypass");
            Policy("{\"AllowPeerReload\":true,\"ConfirmEvery\":true}");RunPeer();
            Check(confirms==3 && starts==1,"every confirmation bypass");
            for(int i=0;i<2;i++){
                var gate=new TaskCompletionSource<bool>();answer=gate.Task;
                var work=AskPeer();WaitDialog(()=>confirms==4+i);
                if(i==0)current=false;else Policy("{}");
                gate.SetResult(true);work.GetAwaiter().GetResult();current=true;
                Check(starts==1,"approval survived identity/policy change");
            }
            answer=null;RunPeer();Check(starts==2 && confirms==6,"fresh approval failed");
            Policy("{\"AllowPeerReload\":true}");answer=Task.FromResult(false);
            Plugin.RequestPeerReload(new("三号",()=>{},()=>denied++,true)).GetAwaiter().GetResult();
            Check(starts==2 && confirms==7,"peer desync bypass");answer=null;Policy("{}");
        });
        Test("SL ordinary confirmation is not divergence consent; explicit local/peer warnings are",c=>{
            Invoke("NewSession");ActiveEntry=Save(c);starts=confirms=0;Trusted=true;answer=Task.FromResult(true);
            SetField("options",Invoke<object>("ParseOptions","{\"ConfirmEvery\":true}"));
            Decide().GetAwaiter().GetResult();Check(starts==1 && confirms==1 && !approvedDiverged,"ConfirmEvery allowed unreported desync");
            SetField("options",Invoke<object>("ParseOptions","{}"));
            LanCrew.Plugin.RequestPeerReload(new("guest",()=>{},()=>{})).GetAwaiter().GetResult();
            Check(starts==2 && confirms==2 && !approvedDiverged,"manual peer approval allowed unreported desync");
            LanCrew.Plugin.RequestPeerReload(new("guest",()=>{},()=>{},true)).GetAwaiter().GetResult();
            Check(starts==3 && confirms==3 && approvedDiverged,"explicit peer warning not approved");
            Trusted=false;Decide().GetAwaiter().GetResult();Check(starts==4 && confirms==4 && approvedDiverged,"explicit local warning not approved");
            Trusted=true;answer=null;
        });
        Test("SL authorization revoked across off/on but stable during HUD drag",c=>{
            void Set(string json)=>Invoke("ApplyOptions",Invoke<object>("ParseOptions",json));
            Set("{\"AllowPeerReload\":true}");
            var check=new Plugin.PeerRequest("guest",()=>{},()=>{}).Bind();
            const string moved="{\"AllowPeerReload\":true,\"HudX\":0.4,\"HudY\":0.6}";
            Set(moved);check();Set("{}");Set(moved);Fails<IOException>(check);Set("{}");
        });
        Test("SL admission, session, epoch, global throttle and monotonic replay guard",c=>{
            AdmissionTransport.Reset();var gate=new ReloadRequests();var room=AdmissionTransport.Session;
            var f=ReloadWire.Decode(ReloadWire.Encode(new(){Operation="ask",Session=room,Epoch=3,Index=1}));
            bool OK(ReloadFrame frame,long time,ulong from=2)=>gate.Accept(frame,from,room,3,time,AdmissionTransport.ReloadGuest(from)!=null);
            void Admit(ulong slot,int version)=>AdmissionTransport.Register(new SlotReservations().Reserve(5000+slot,slot,"guest",[1],
                new PeerCapabilities{ReloadVersion=version,Platform="Linux"}));
            Check(!OK(f,0) && !OK(f,0,1),"stranger or host accepted");Admit(2,2);
            Check(!OK(f,0),"incompatible guest accepted");Admit(2,3);Admit(3,3);
            foreach(var bad in new[]{f with {Session="old"},f with {Epoch=2},f with {Index=0},f with {Slots=[2]},f with {Ending="retry"}})
                Check(!OK(bad,0),"stale or malformed ask");
            Check(OK(f,0) && !OK(f,1,3) && !OK(f with {Index=2},4999) && !OK(f with {Index=2},5000) && !OK(f,6000,3),"throttle replay");
            Check(OK(f with {Index=3},6000) && !OK(f,12000),"old request replay");
            AdmissionTransport.Reset();Check(!OK(f with {Index=4},13000),"stale admission");
        });
        Test("SL progress stages, ready counts, waiting names and invalid slots",c=>{
            string? Text(string phase,params ulong[] ids)=>ReloadProgress.Text(phase,[1,2,3],ids,id=>id==1?"甲":id==2?"乙":"丙");
            int i=0;
            foreach(var phase in new[]{"available","ready","checked","armed","built","loaded","state","verified","finished"}){
                var text=Text(phase,1,3)!;
                Check(text.Contains($"{++i}/9") && text.Contains("就绪 1/3") && text.EndsWith("等待：甲、丙"),"stage or names");
            }
            Check(Text("loaded")!.EndsWith("3/3") && Text("bad",2)==null && Text("loaded",2,2)==null && Text("ready",4)==null,"invalid progress accepted");
        });
        Test("SL single-use prefetch: disk replacement, source, scope, write, cancellation, late completion",c=>{
            var e=ActiveEntry=Save(c);var ahead=SaveLibrary.Ahead;var room=AdmissionTransport.Session;
            Task Warm()=>ahead.Warm(c,e,room,SaveLibrary.ArchiveGeneration,SaveLibrary.WriteVersion);
            VerifiedSave Read()=>SaveLibrary.EnsureSaved().GetAwaiter().GetResult();
            Warm().Wait();var first=Read();Check(first.CachedRoom!=null && Read().CachedRoom==null,"not a single hit");
            var path=FileAt(c,e,"native-run.save");var stamp=File.GetLastWriteTimeUtc(path);
            Warm().Wait();File.WriteAllBytes(path,Payload(2));File.SetLastWriteTimeUtc(path,stamp);
            Fails<InvalidDataException>(()=>Read());
            Fails<InvalidDataException>(()=>c.CheckReadAhead(e,Payload(2),default)); // same as disk, wrong digest
            File.WriteAllBytes(path,Payload(1));
            Warm().Wait();ManifestAs(c,e with {SourceKey=new string('A',64)});Fails<IOException>(()=>Read());ManifestAs(c,e);
            Warm().Wait();AdmissionTransport.Reset();Check(Read().CachedRoom==null,"crossed session");room=AdmissionTransport.Session;
            Warm().Wait();SaveLibrary.BeginCapture();try{Fails<IOException>(()=>Read());}finally{SaveLibrary.EndCapture();}
            Fails<IOException>(()=>SaveLibrary.CheckPoint(first,default));Check(Read().CachedRoom==null,"stale after write");
            Warm().Wait();using var stop=new CancellationTokenSource();stop.Cancel();
            Fails<OperationCanceledException>(()=>SaveLibrary.EnsureSaved(false,stop.Token).GetAwaiter().GetResult());
            ahead.Clear();readGate=new(false);reading=new(false);var slow=Warm();
            try{
                Check(reading.Wait(5000),"prefetch worker not reached");
                Check(ReferenceEquals(slow,Warm()),"duplicate worker");ahead.Clear();
                Check(Warm().IsCompleted,"queued additional prefetch");
            }finally{readGate.Set();slow.Wait();readGate=null;reading=null;}
            Check(Read().CachedRoom==null,"late prefetch published");
            readGate=new(false);reading=new(false);var pending=SaveLibrary.EnsureSaved();
            try{
                Check(reading.Wait(5000),"live read did not start");
                SaveLibrary.BeginCapture();SaveLibrary.EndCapture(); // writes that finish before the reader returns also invalidate it
            }finally{readGate.Set();}
            Fails<IOException>(()=>pending.GetAwaiter().GetResult());readGate=null;reading=null;
            Warm().Wait();ActiveEntry=Save(c,2,e);Check(Read().CachedRoom==null,"crossed revision");
        });
        Test("SL cold and warm same 4 MiB temporary archive",ReadAheadBench);
    }
    static void ReadAheadBench(RunCatalog c)
    {
        var data=Enumerable.Repeat((byte)' ',4*1024*1024).ToArray();Payload(1).CopyTo(data,0);
        var e=ActiveEntry=c.Commit(Save(c),data);var cache=SaveLibrary.Ahead;
        long[] ticks=new long[3],alloc=new long[3];
        const int n=16;
        void Time(int i,Action work){
            long before=GC.GetTotalAllocatedBytes(true);long start=Stopwatch.GetTimestamp();
            work();ticks[i]+=Stopwatch.GetTimestamp()-start;alloc[i]+=GC.GetTotalAllocatedBytes(true)-before;
        }
        for(int j=-2;j<n;j++){
            if(j==0){Array.Clear(ticks);Array.Clear(alloc);}
            foreach(var warm in (j%2==0?new[]{false,true}:new[]{true,false})){
                cache.Clear();
                if(warm)Time(2,()=>cache.Warm(c,e,AdmissionTransport.Session,SaveLibrary.ArchiveGeneration,SaveLibrary.WriteVersion).Wait());
                VerifiedSave point=null!;
                Time(warm?1:0,()=>point=SaveLibrary.EnsureSaved().GetAwaiter().GetResult());
                Check((point.CachedRoom!=null)==warm && point.Bytes.SequenceEqual(data),"unexpected hit or wrong bytes");
            }
        }
        foreach(int i in new[]{0,1,2})Console.WriteLine($"SL-READ-AHEAD {new[]{"cold","warm","background"}[i]} n={n} avgMs={ticks[i]*1000d/Stopwatch.Frequency/n:F4} allB={alloc[i]/n}");
        Check(alloc[1]<alloc[0]/2,"warm allocation not reduced");
    }
}
