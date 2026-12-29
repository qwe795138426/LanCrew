using System.Diagnostics;
using System.Security.Cryptography;
using Sts2LanCoop.Core;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using HarmonyLib;

// Managed component benchmark. No sockets, engine calls or sleeps. Completion time
// sums the measured work, while frames describe scheduler cost independently.
static partial class Tests
{
    static long networkSink;
    static void NetworkBench()
    {
        const int seed=604;
        var rng=new Random(seed);
        var packets=Enumerable.Range(0,8192).Select(_=>{
            var data=new byte[1024];rng.NextBytes(data);
            return new ENetPacket([(byte)ENetPacketType.ApplicationMessage,..GameEpochWire.Wrap(0,data)]);
        }).ToArray();
        var save=new byte[4*1024*1024];rng.NextBytes(save);
        var description=new ReloadFrame{Operation="probe",Session=new string('a',32),Request=new string('b',32),Epoch=1,
            RunId=new string('c',32),Revision=new string('d',32),Digest=Convert.ToHexString(SHA256.HashData(save)),Length=save.Length,Slots=[1,42,43,44]};
        Console.WriteLine($"seed={seed} runtime={Environment.Version} dispatch={AccessTools.Method(typeof(ENetHost),"HandlePacketReceived")} handshake={AccessTools.Method(typeof(ENetHost),"DoClientHandshake")}");
        foreach(var before in new[]{true,false}){
            var pending=Enumerable.Range(0,8).ToDictionary(i=>i,i=>0L);
            var peers=new List<object>();
            int frames=0;
            // Preserve the old Pending.ToArray and both native sweeps for comparison.
            void LegacySweep(){var dead=new List<object>();foreach(var peer in peers)dead.Add(peer);foreach(var peer in dead)networkSink++;}
            var ledger=new AdmissionPeers<int>();
            for(int i=0;i<8;i++)ledger.Connect(i,0);
            Report("idle8",before,()=>{
                if(before){
                    LegacySweep();
                    foreach(var p in pending.ToArray()) if(p.Value>0)networkSink++;
                    LegacySweep();
                }else{
                    ledger.Sweep(frames/4,static _=>false,static _=>throw new Exception());
                }
                return ++frames==30000;
            });
            int next=0;
            Report("burst8192",before,()=>{
                var budget=new ReceiveBudget();budget.Begin(0,Stopwatch.GetTimestamp());
                for(int i=0;next<packets.Length && (before?i<256:budget.Available(Stopwatch.GetTimestamp()));i++){
                    var packet=packets[next++];
                    if(before?AdmissionWire.IsControl(packet.AsAppMessage()):AdmissionWire.IsNamesEnvelope(packet.AllBytes))throw new Exception();
                    if(!before)budget.Count(packet.AllBytes.Length);
                    if(!GameEpochWire.TryRead(0,packet.AsAppMessage(),out var body))throw new Exception();
                    networkSink+=body[0];
                }
                return next==packets.Length;
            });
            int index=0;
            var pacer=new TransferPacer();
            var quality=default(LinkQuality).Observe(30,0,0).Observe(32,0,100);
            var downloads=Enumerable.Range(0,3).Select(_=>new ReloadDownload(save.Length,description.Digest)).ToArray();
            Report("SL4MiB-3",before,()=>{
                int limit=before?(index==0?1:4):pacer.Next(quality.Pace(100),3);
                while(limit-->0 && index<256){
                    int offset=index*ReloadWire.ChunkSize;
                    var chunk=before?description with {Operation="chunk",Index=index,Data=save[offset..(offset+ReloadWire.ChunkSize)]}:null;
                    var encoded=before?null:ReloadWire.EncodeChunk(description,index,save.AsSpan(offset,ReloadWire.ChunkSize));
                    foreach(var receiver in downloads){
                        var frame=ReloadWire.Decode(encoded??ReloadWire.Encode(chunk!));
                        receiver.Add(frame.Index,frame.Data);
                    }
                    index++;
                }
                if(index!=256)return false;
                foreach(var d in downloads){
                    // Wait here only in the benchmark to include SHA-256 and byte comparison in both totals.
                    var result=before?d.Complete():d.VerifyAsync(default).GetAwaiter().GetResult();
                    Check(result.AsSpan().SequenceEqual(save),"transfer mismatch");
                }
                return true;
            });
        }
    }
    static void Report(string name,bool before,Func<bool> process){
        var us=new double[40000];var allocations=new long[us.Length];int frames=0;
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        while(true){
            long start=Stopwatch.GetTimestamp(),allocated=GC.GetAllocatedBytesForCurrentThread();
            bool done=process();
            allocations[frames]=GC.GetAllocatedBytesForCurrentThread()-allocated;
            us[frames++]=(Stopwatch.GetTimestamp()-start)*1000000d/Stopwatch.Frequency;
            if(done)break;
        }
        Array.Sort(us,0,frames);Array.Sort(allocations,0,frames);int p95=(int)Math.Ceiling(frames*.95)-1;
        Console.WriteLine($"{(before?"old":"new")} {name} frames={frames} avg_us={us.Sum()/frames:F3} p95_us={us[p95]:F3} max_us={us[frames-1]:F2} B/frame={allocations.Sum()/frames} p95_B={allocations[p95]} B={allocations.Sum()} work_ms={us.Sum()/1000:F3}");
    }
}
