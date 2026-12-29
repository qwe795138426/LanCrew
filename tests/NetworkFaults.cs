using System.Text.Json;
using System.Security.Cryptography;
using System.Net;
using System.Net.Sockets;
using Sts2LanCoop.Core;
using Core=Sts2LanCoop.Mod;

static partial class Tests
{
    static void PacketAllocationCheck(){
        var map=new NativeMessageMap(["A","B","C"],["B","A","C"]);
        foreach(int length in new[]{9,50,1024,16384})foreach(byte id in new byte[]{0,1,2}){
            var input=new byte[length+1];new Random(length).NextBytes(input);input[0]=3;input[1]=id;
            var snapshot=input.ToArray();
            byte[] Before()=>GameEpochWire.WrapPacket(input[0],4,map.ToHost(input[1..]));
            byte[] After(){
                var packet=GameEpochWire.WrapPacket(input[0],4,input.AsSpan(1));
                map.TranslateOwned(packet.AsSpan(GameEpochWire.PacketHeader),true);return packet;
            }
            var result=After();Check(result.SequenceEqual(Before()) && input.SequenceEqual(snapshot),"frame or source changed");
            var wire=result[1..];Check(GameEpochWire.TryRead(4,wire,out var bytes),"epoch decode");
            map.TranslateOwned(bytes,false);
            Check(bytes.AsSpan().SequenceEqual(input.AsSpan(1)) && result.AsSpan(1).SequenceEqual(wire),"roundtrip alias");
            if(id==1)continue;
            const int count=10000;
            long Alloc(Func<byte[]> wrap){
                for(int n=0;n<32;n++)GC.KeepAlive(wrap());
                long start=GC.GetAllocatedBytesForCurrentThread();
                for(int n=0;n<count;n++)GC.KeepAlive(wrap());
                return (GC.GetAllocatedBytesForCurrentThread()-start)/count;
            }
            if(length<=1024){
                var before=Alloc(Before);var after=Alloc(After);
                Check(before-after>=length,"intermediate buffer not eliminated");
                Console.WriteLine($"ALLOC packet length={length} remap={id==0} n={count} B/op {before} -> {after}");
            }
        }
        Fails<InvalidDataException>(()=>map.TranslateOwned(new byte[8],true));
        Fails<InvalidDataException>(()=>map.TranslateOwned(new byte[]{3,0,0,0,0,0,0,0,0},false));
    }
    static void NetworkFaults(){
        // Eagerly resolve the game's private delegate signatures without creating a SceneTree.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Core.AdmissionTransport).TypeHandle);
        Check(LinkWait.TimeoutMs==60000 && HarmonyLib.AccessTools.Field(typeof(MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetClient),"_peer")?.FieldType==typeof(Godot.ENetPacketPeer),"client timeout binding");
        WaitLifecycleFaults();
        NativePacketBoundaryTests();
        var adaptive=new LinkWait();
        for(ulong i=0;i<20;i++)adaptive.Step(i*500,i*500,false,0,false,i%2==0?1000:250);
        Check(adaptive.GraceMs>3000 && adaptive.GraceMs<=6500,"jitter did not extend wait grace");
        ulong grace=adaptive.GraceMs;
        Check(!adaptive.Step(12500,9500,false,0,false,4000) && adaptive.GraceMs==grace,"duplicate learned as RTT");
        Check(adaptive.Step(9500+grace,9500,false,0),"jitter concealed an actual outage");
        var cleanLink=new LinkWait();
        for(ulong i=0;i<30;i++)cleanLink.Step(i*500,i*500,false,0,false,80);
        Check(cleanLink.GraceMs==3000,"healthy link delayed");
        var gate=new FlushGate();
        Check(gate.Schedule(42,out var oldFlush),"first deferred flush");
        for(int i=0;i<1000;i++)Check(!gate.Schedule(42,out _),"duplicate during burst");
        gate.Reset();Check(gate.Schedule(42,out var newFlush)&&!gate.Take(oldFlush)&&gate.Take(newFlush),"old flush crossed session");
        Check(!gate.Take(newFlush)&&!gate.Schedule(42,out _)&&gate.Schedule(43,out _),"one flush per frame");
        var backlog=new Queue<int>(Enumerable.Range(0,10000));var drain=new ReceiveBudget();int received=0;
        for(ulong frame=1;backlog.Count>0;frame++){
            drain.Begin(frame,0);var batch=0;
            while(backlog.Count>0 && drain.TryHostPoll(0)){
                Check(backlog.Dequeue()==received++,"backlog reorder");drain.Count(16384);batch++;
            }
            Check(batch==16,"client catch-up burst not capped before dequeue");
        }
        Check(received==10000,"client backlog lost");
        Console.WriteLine($"PASS transport: adaptive grace {grace} ms, healthy 3000 ms; 1001 sends coalesced; 10000 ordered backlog / 625 batches");
        var pause=new LinkWait();
        Check(!pause.Step(0,0,false,0)&&!pause.Step(2999,0,false,1)&&pause.Step(3000,0,false,1),"wait threshold");
        Check(pause.Step(26000,0,false,1)&&pause.Step(26100,26100,false,.2)&&pause.Step(27100,26100,false,.2),"silence or duplicate resumed");
        Check(!pause.Step(27200,27200,false,.1),"fresh receipts failed to resume");
        var slow=new LinkWait();Check(!slow.Step(0,0,true,0)&&!slow.Step(7999,0,true,1)&&slow.Step(8000,0,true,1),"loading threshold");
        var burst=new LinkWait();Check(!burst.Step(1,1,false,.9)&&!burst.Step(2000,2000,false,.01),"isolated loss locked controls");
        Check(!burst.Step(2300,2300,false,.8)&&burst.Step(5300,5300,false,.9),"persistent heavy loss missed");
        var stalled=new LinkWait();stalled.Step(0,0,false,0);
        Check(!stalled.Step(5200,0,false,.8,true) && !stalled.Step(5700,5600,false,0),"local pause blamed remote");
        Check(!stalled.Step(9500,5600,false,1,true) && stalled.Step(11500,5600,false,1,true),"repeated stalls hid outage");
        Check(stalled.Step(12000,12000,false,.1) && stalled.Step(16000,16000,false,.1,true),"gap counted toward recovery");
        Check(!stalled.Step(17000,17000,false,.1),"renewed recovery denied");
        var roomId=Guid.NewGuid().ToString("N");var tx=new WaitPulse();var rx=new WaitPulse();
        Check(tx.Send(roomId,1,0,0)==null,"unexpected idle traffic");
        var notice=tx.Send(roomId,1,42,10)!;
        Check(notice.Length==45 && AdmissionWire.IsNamesEnvelope([(byte)MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetPacketType.ApplicationMessage,..notice]),"wrong native envelope");
        Check(tx.Send(roomId,1,42,1509)==null,"wait flood");
        rx.Receive(notice,roomId,1,44,10);Check(rx.Current(1,20)==42 && rx.Current(2,20)==0,"target or epoch");
        rx.Receive(notice,roomId,1,44,4400);Check(rx.Current(1,4510)==0,"duplicate renewed expired wait");
        var newer=tx.Send(roomId,1,42,4600)!;
        rx.Receive(newer,Guid.NewGuid().ToString("N"),1,44,4600);rx.Receive(newer,roomId,2,44,4600);
        for(int n=0;n<45;n++)rx.Receive(newer.AsSpan(0,n),roomId,1,44,4600);
        Check(rx.Current(1,4600)==0,"old room, epoch or truncated frame");
        rx.Receive(newer,roomId,1,44,4610);Check(rx.Current(1,4610)==42,"renewal lost");
        var self=new WaitPulse();self.Receive(newer,roomId,1,42,4600);Check(self.Current(1,4600)==0,"waiting for myself");
        var clear=tx.Send(roomId,1,0,4700)!;rx.Receive(clear,roomId,1,44,4700);rx.Receive(newer,roomId,1,44,4800);
        Check(rx.Current(1,4800)==0 && tx.Send(roomId,1,0,5200)!=null && tx.Send(roomId,1,0,5700)!=null && tx.Send(roomId,1,0,6200)==null,"late wait resurrected or unbounded clear");
        // Lost unlock, lost renewals, duplicate and reordered delivery cannot pin the panel.
        var scheduler=new WaitPulse();var observer=new WaitPulse();var count=0;
        for(ulong tick=0;tick<60000;tick+=500){
            if(scheduler.Send(roomId,3,42,tick) is not {} message)continue;
            if(count++%2==0)observer.Receive(message,roomId,3,99,tick);
            Check(observer.Current(3,tick)==42,"one lost renewal cleared wait");
        }
        Check(count==40 && observer.Current(3,62000)==0,"lost release left stale wait");
        var heartbeatGap=new LinkWait();
        Check(!heartbeatGap.Step(0,0,false,0) && heartbeatGap.Step(3500,0,false,1) &&
            heartbeatGap.Step(4000,4000,false,.1) && heartbeatGap.Step(7000,7000,false,.1),"stale verification survived polling gap");
        Console.WriteLine("PASS team wait: local stalls, sustained loss, recovery, self, reordering, duplicate, epoch, session, expiry, 45-byte pulse, 50% notification loss");
        PacketAllocationCheck();
        var budget=new ReceiveBudget();
        budget.Begin(1,0);
        for(int i=0;i<ReceiveBudget.Events;i++){Check(budget.Available(0),"early stop");budget.Count(1);}
        Check(!budget.Available(0),"event cap");budget.Pause(0);budget.Begin(1,1000);
        Check(!budget.Available(1001),"same frame reset");
        budget.Begin(2,0);budget.Count(ReceiveBudget.Bytes);Check(!budget.Available(0),"byte cap");
        budget.Begin(3,0);budget.Pause(ReceiveBudget.Ticks/2);budget.Begin(3,ReceiveBudget.Ticks*4);
        Check(budget.Available(ReceiveBudget.Ticks*4)&&!budget.Available(ReceiveBudget.Ticks*5),"time cap");
        var hostBudget=new ReceiveBudget();var window=new HostPollWindow();
        for(ulong frame=0;frame<10000;frame++){
            hostBudget.Begin(frame,0);
            var delayed=ReceiveBudget.Ticks*8;
            Check(!hostBudget.Available(delayed)&&hostBudget.TryHostPoll(delayed),"preempted first poll starved");
            hostBudget.Pause(delayed);hostBudget.Begin(frame,delayed);
            Check(!hostBudget.TryHostPoll(delayed),"repeated same-frame empty poll bypass");
        }
        hostBudget.Begin(10000,0);hostBudget.Count(ReceiveBudget.Bytes);
        Check(!hostBudget.TryHostPoll(0),"first poll bypassed byte cap");
        for(int i=0;i<=1000;i++)Check(window.Record(10*i,false)==null,"healthy log spam");
        Check(window.Record(10200,true)==null && window.Record(20000,false) is { } line &&
            line.Contains("gaps100ms=2") && line.Contains("budgetHits=1"),"poll delay diagnostics");
        Console.WriteLine("PASS 10000 simulated preemptions: first host poll 0 -> 10000; second over-budget poll 0");
        var connections=new AdmissionPeers<int>();int closed=0;
        for(int i=0;i<12;i++)Check(connections.Connect(i,0),"connect");
        Check(!connections.Connect(12,1)&&!connections.Connect(4,1),"overflow");
        connections.Admit(1,42,0);Check(connections.Active(1)&&!connections.Pending(1,1),"admission");
        Fails<InvalidDataException>(()=>connections.Admit(2,42,1));
        Check(connections.Pending(3,14999,true)&&!connections.Pending(2,15000),"timeout");
        connections.Sweep(15000,_=>false,_=>closed++);
        Check(closed==10 && connections.Count==2,"stale pending");
        connections.Sweep(31000,i=>i==1,_=>closed++);
        Check(closed==12 && connections.Count==0,"dead peer");
        for(int i=0;i<10000;i++){Check(connections.Connect(i,i),"reconnect");connections.Admit(i,42,i);Check(connections.Remove(i)==42,"release");}
        Check(connections.Count==0,"peer leak");
        Console.WriteLine("PASS service budgets, timeout, capacity, disconnect and 10000 reclaims");
        var shuffled=new byte[1024];new Random(604).NextBytes(shuffled);
        Check(GameEpochWire.WrapPacket(3,4,shuffled).AsSpan(1).SequenceEqual(GameEpochWire.Wrap(4,shuffled)),"epoch format");
        Check(!GameEpochWire.TryRead(5,GameEpochWire.Wrap(4,shuffled),out _),"old epoch");
        var wire=new ReloadFrame{Operation="chunk",Session=new string('0',32),Request=new string('1',32),Epoch=ulong.MaxValue};
        foreach(int length in new[]{1,2,3,16383,16384}){
            var binary=new byte[length];new Random(604).NextBytes(binary);
            var encoded=ReloadWire.EncodeChunk(wire,1023,binary);
            var decoded=JsonSerializer.Deserialize<ReloadFrame>(encoded.AsSpan(4))!;
            Check(ReloadWire.Matches(encoded)&&decoded.Data.SequenceEqual(binary)&&decoded.Epoch==wire.Epoch && decoded.Index==1023,"legacy SL3 decoder");
        }
        var admission=AdmissionWire.Encode(new(){Operation="names",Names=new(){{"1","host"}}});
        Check(AdmissionWire.IsNamesEnvelope([(byte)MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetPacketType.ApplicationMessage,..admission]),"names detection");
        Fails<InvalidDataException>(()=>AdmissionWire.Decode(AdmissionWire.Encode(new(){Names=null!})));
        Fails<InvalidDataException>(()=>AdmissionWire.Decode(AdmissionWire.Encode(new(){Slots=[null!]})));
        Fails<InvalidDataException>(()=>AdmissionWire.Decode(new byte[600000]));
        Fails<JsonException>(()=>AdmissionWire.Decode([..AdmissionWire.Magic,0]));
        Fails<InvalidDataException>(()=>ReloadWire.Decode(ReloadWire.Encode(new(){Operation="chunk",Data=null!})));
        Fails<InvalidDataException>(()=>ReloadWire.Decode(ReloadWire.Encode(new(){Operation="ready",Data=[1]})));
        Fails<InvalidDataException>(()=>ReloadWire.Decode(ReloadWire.Encode(new(){Operation="chunk",Index=-1,Data=[1]})));
        Fails<InvalidDataException>(()=>new ReloadDownload(ReloadWire.MaximumSaveBytes+1,new string('0',64)));
        var download=new ReloadDownload(2,new string('0',64));
        Fails<InvalidDataException>(()=>download.VerifyAsync(default));
        Fails<InvalidDataException>(()=>download.Add(3,[1,2]));
        download.Add(0,[1,2]);download.Add(0,[1,2]);
        Fails<InvalidDataException>(()=>download.Add(0,[2,1]));
        Fails<InvalidDataException>(()=>download.VerifyAsync(default).GetAwaiter().GetResult());
        Fails<InvalidDataException>(()=>download.Add(0,[1,2]));
        var cancelled=new ReloadDownload(2,new string('0',64));cancelled.Add(0,[1,2]);
        Fails<OperationCanceledException>(()=>cancelled.VerifyAsync(new CancellationToken(true)).GetAwaiter().GetResult());
        Console.WriteLine("PASS malformed frames, stale epoch, missing/duplicate/conflicting chunks, digest, cancel");
        Check(TunnelDiagnostics.Describe(33771,"",null,0,0).Contains("未配置"),"FRP empty");
        Check(TunnelDiagnostics.Describe(33771,"tunnel.invalid:0",33771,0,0).Contains("无效"),"FRP address");
        Check(TunnelDiagnostics.Describe(33771,"tunnel.invalid:6000",33772,0,0).Contains("不符"),"FRP local");
        Check(TunnelDiagnostics.Describe(33771,"tunnel.invalid:6000",33771,0,0).Contains("尚无连接"),"FRP no traffic");
        Check(TunnelDiagnostics.Describe(33771,"tunnel.invalid:6000",33771,1,0).Contains("尚未收到数据"),"FRP no message");
        var report=TunnelDiagnostics.Describe(33771,"tunnel.invalid:6000",33771,1,2);
        Check(report.Contains("未验证") && !report.Contains("tunnel.invalid"),"FRP disclosure");
        Console.WriteLine("PASS simulated FRP "+report);
        var measured=default(LinkQuality).Observe(double.NaN,double.NaN,10);
        Check(measured.Text.Contains("暂无") && !measured.Fresh(10),"invalid feedback");
        measured=measured.Observe(30,0,100);
        Check(measured.Jitter==null&&!measured.Fresh(8100),"sample age");
        measured=measured.Observe(80,.02,200);
        Check(measured.Jitter==50 && measured.Pace(200)==1,"jitter");
        Check(measured.Observe(80,.08,210,false).Jitter==50,"loss not a heartbeat");
        Check(measured.Pace(8200)==2,"old feedback reused");
        var changing=new TransferPacer();
        for(int i=0;i<20;i++)changing.Next(6,1);
        Check(changing.Next(6,1)==6 && changing.Next(1,1)==1 && changing.Next(6,1)==1,"backoff and gradual recovery");
        var sync=new SyncDownloadWindow(SyncTransferWire.ChunkSize*2+8,0);
        long committed=0;
        foreach(var offset in sync.Fill().ToArray().Reverse()){
            var chunk=new byte[offset==SyncTransferWire.ChunkSize*2?8:SyncTransferWire.ChunkSize];
            sync.Receive(offset,chunk);
            while(sync.TakeNext(out var block))committed+=block.Length;
        }
        Check(committed==SyncTransferWire.ChunkSize*2+8 && sync.Complete,"reordered async sync");
        Console.WriteLine("PASS stale samples, pacing backoff and async sync ordering");
        LinkSimulation(false);LinkSimulation(true);
    }
    static void LinkSimulation(bool impaired){
        // Actual localhost datagrams, virtual delivery clock. Retries model ENet's reliable channel.
        using var src=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        using var dst=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        dst.Client.ReceiveTimeout=1500;
        var random=new Random(604);var data=new byte[2*1024*1024+71];random.NextBytes(data);
        var frame=new ReloadFrame{Session=new string('a',32),Request=new string('b',32),Epoch=99,Length=data.Length,Digest=Convert.ToHexString(SHA256.HashData(data))};
        var download=new ReloadDownload(data.Length,frame.Digest);
        var pacer=new TransferPacer();var link=default(LinkQuality);
        int sent=0,received=0,late=0,loss=0,peak=0,maxReceived=-1,minPace=6,maxPace=0;
        int count=(data.Length+ReloadWire.ChunkSize-1)/ReloadWire.ChunkSize;
        var queue=new PriorityQueue<byte[],(long Due,int Order)>();long now=0;
        for(;received<count;now+=16){
            Check((ulong)now<TransferPacer.Window(frame.Length),"deadline");
            int delay=impaired?random.Next(125,196):15;
            if(now%64==0) link=link.Observe(delay*2,impaired && loss>0?.08:0,now);
            int pace=pacer.Next(link.Pace(now),1);
            maxPace=Math.Max(pace,maxPace);minPace=Math.Min(pace,minPace);
            for(int i=0;sent<count && i<pace;i++){
                int offset=sent*ReloadWire.ChunkSize;
                var packet=ReloadWire.EncodeChunk(frame,sent,data.AsSpan(offset,Math.Min(data.Length-offset,ReloadWire.ChunkSize)));
                // One dropped attempt per 13 chunks, recovered after one extra simulated RTT.
                bool dropped=impaired&&sent%13==0;if(dropped)loss++;
                queue.Enqueue(packet,(now+delay*(dropped?3:1),sent));sent++;
            }
            peak=Math.Max(peak,queue.Count);
            while(queue.TryPeek(out _,out var due)&&due.Due<=now){
                var bytes=queue.Dequeue();src.Send(bytes,(IPEndPoint)dst.Client.LocalEndPoint!);
                var remote=new IPEndPoint(IPAddress.Any,0);var chunk=ReloadWire.Decode(dst.Receive(ref remote));
                Check(chunk.Request==frame.Request&&chunk.Session==frame.Session&&chunk.Epoch==frame.Epoch,"wire identity");
                if(chunk.Index<maxReceived)late++;maxReceived=Math.Max(maxReceived,chunk.Index);
                download.Add(chunk.Index,chunk.Data);received++;
            }
        }
        Check(download.VerifyAsync(default).GetAwaiter().GetResult().SequenceEqual(data)&&queue.Count==0,"delivery");
        Check(impaired?late>0&&loss>0&&maxPace==1:maxPace==6&&late==0,$"adaptation weak={impaired}, late={late}, pace={minPace}-{maxPace}");
        Console.WriteLine($"PASS simulated {(impaired?"weak":"LAN")} chunks={count} retries={loss} reordered={late} peak_queue={peak} pace={minPace}-{maxPace} virtual_ms={now} digest=OK");
    }
}
