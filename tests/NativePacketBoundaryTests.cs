using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    private static readonly Queue<ENetServiceData> packetBoundaryQueue = new();
    private static int packetBoundaryPolls;
    private static bool PacketBoundaryPoll(out ENetServiceData? data, ref bool __result)
    {
        packetBoundaryPolls++;
        data=packetBoundaryQueue.Count==0?null:packetBoundaryQueue.Dequeue();
        __result=data.HasValue;
        return false;
    }
    private static bool PacketBoundaryTime(ref ulong __result){__result=100;return false;}
    private static bool PacketBoundaryAlive(ref bool __result){__result=false;return false;}
    private static bool PacketBoundaryWarning(Exception ex)=>throw new InvalidOperationException("Unexpected packet boundary failure",ex);

    // Synthetic ENet queue, clock, peer liveness, a single-type registry and editor/version
    // globals isolate the fixture; unexpected warnings fail it. The admitted host pump,
    // native packet parser, LAN epoch route, native deserializer and message bus run.
    // This does not exercise a live ENet connection or native game event lifecycle.
    private static void NativePacketBoundaryTests()
    {
        var log=AccessTools.Method(typeof(MegaCrit.Sts2.Core.Logging.Logger),"GetIsRunningFromGodotEditor");
        var version=AccessTools.Method(typeof(PeerVersionInfo),"LocalDefault");
        var frame=AccessTools.Method(typeof(Engine),nameof(Engine.GetProcessFrames));
        var clock=AccessTools.Method(typeof(Time),nameof(Time.GetTicksMsec));
        var poll=AccessTools.Method(typeof(TransportObservation),"Poll");
        var dead=AccessTools.Method(typeof(AdmissionTransport),"Dead");
        var warning=AccessTools.Method(typeof(AdmissionTransport),"Warn");
        var route=AccessTools.Method(typeof(NetHostGameService),nameof(NetHostGameService.OnPacketReceived));
        var hostSet=AccessTools.PropertySetter(typeof(LanSession),"HostedService");
        var activeSet=AccessTools.PropertySetter(typeof(LanSession),"Active");
        var epochSet=AccessTools.PropertySetter(typeof(QuickReload),"Epoch");
        var previousEpoch=QuickReload.Epoch;
        var settings=AccessTools.Field(typeof(LanSession),"_settings");
        var previousSettings=settings.GetValue(null);
        var messageCache=AccessTools.Field(typeof(MessageTypes),"_cache");
        var previousCache=messageCache.GetValue(null);
        var hooks=new (MethodBase Target,string Prefix)[]{
            (log,nameof(OutsideEditor)),(version,nameof(TestPeerVersion)),(frame,nameof(ReadSyntheticFrame)),
            (clock,nameof(PacketBoundaryTime)),(poll,nameof(PacketBoundaryPoll)),
            (dead,nameof(PacketBoundaryAlive)),(warning,nameof(PacketBoundaryWarning))};
        foreach(var (target,prefix) in hooks)Hooks.Patch(target,prefix:new HarmonyMethod(typeof(Tests),prefix));
        Hooks.Patch(route,prefix:new HarmonyMethod(typeof(ReloadHostRoute),"Prefix"));
        try
        {
            AdmissionTransport.Reset();
            settings.SetValue(null,new LanSettings{PlayerId=8001,PlayerName="fixture"});
            // A single native message type replaces the game/mod startup registry only.
            var cache=RuntimeHelpers.GetUninitializedObject(messageCache.FieldType);
            AccessTools.Field(messageCache.FieldType,"_typeToId").SetValue(cache,new Dictionary<Type,int>{{typeof(OptionIndexChosenMessage),0}});
            AccessTools.Field(messageCache.FieldType,"_idToType").SetValue(cache,new List<Type>{typeof(OptionIndexChosenMessage)});
            messageCache.SetValue(null,cache);
            var host=GameBuild.Host();
            var native=new ENetHost(host);
            AccessTools.Field(typeof(NetHostGameService),"_netHost").SetValue(host,native);
            AccessTools.Field(typeof(ENetHost),"_isConnected").SetValue(native,true);
            var connection=(ENetConnection)RuntimeHelpers.GetUninitializedObject(typeof(ENetConnection));
            GC.SuppressFinalize(connection);
            AccessTools.Field(typeof(ENetHost),"_connection").SetValue(native,connection);
            hostSet.Invoke(null,[host]);activeSet.Invoke(null,[true]);
            var peer=AddPeer(host,2);
            var ledger=(AdmissionPeers<ENetPacketPeer>)AccessTools.Field(typeof(AdmissionTransport),"Peers").GetValue(null)!;
            Check(ledger.Connect(peer,0),"fixture peer connect");ledger.Admit(peer,2,1);
            AdmissionTransport.Register(new SlotReservations().Reserve(8002,2,"fixture",[1]),peer);
            AccessTools.Field(typeof(AdmissionTransport),"_lastBroadcast").SetValue(null,100UL);
            AccessTools.Field(typeof(NativeMessageCompatibility),"_receivedLogs").SetValue(null,3);
            var bus=AccessTools.Field(typeof(NetHostGameService),"_messageBus").GetValue(host)!;
            var serialize=AccessTools.Method(bus.GetType(),"SerializeMessage").MakeGenericMethod(typeof(OptionIndexChosenMessage));
            var option=new OptionIndexChosenMessage{type=OptionIndexType.Event,optionIndex=0};
            object?[] args=[2UL,option,0];
            var serialized=(byte[])serialize.Invoke(bus,args)!;
            var body=serialized.AsSpan(0,(int)args[2]!).ToArray();
            var received=new List<(ulong Sender,uint Index,OptionIndexType Type)>();
            bool leaveOnCallback=false;
            MessageHandlerDelegate<OptionIndexChosenMessage> callback=(message,sender)=>{
                received.Add((sender,message.optionIndex,message.type));
                if(leaveOnCallback)hostSet.Invoke(null,[null]);
            };
            host.RegisterMessageHandler(callback);
            ENetServiceData Event(ulong epoch){
                var wrapped=GameEpochWire.Wrap(epoch,body);
                return new(){type=ENetConnection.EventType.Receive,peer=peer,channel=0,
                    mode=NetTransferMode.Reliable,packetData=ENetPacket.FromAppMessage(wrapped,wrapped.Length).AllBytes};
            }
            void Enqueue(ulong epoch)=>packetBoundaryQueue.Enqueue(Event(epoch));
            void Drain(){for(int i=0;packetBoundaryQueue.Count>0 && i<20;i++){syntheticProcessFrame++;AdmissionTransport.Update(native);}
                Check(packetBoundaryQueue.Count==0,"host receive budget never drained fixture");}
            epochSet.Invoke(null,[42UL]);
            var epoch=QuickReload.Epoch;
            packetBoundaryQueue.Clear();packetBoundaryPolls=0;syntheticProcessFrame=100;
            Enqueue(epoch);Drain();
            Check(received.Count==1 && received[0]==(2UL,0U,OptionIndexType.Event) && AdmissionTransport.ReceiveEvents==1,
                "one native option packet did not reach the bus exactly once");
            Enqueue(epoch);Enqueue(epoch);Drain();
            Check(received.Count==3 && received.All(x=>x==(2UL,0U,OptionIndexType.Event)) && AdmissionTransport.ReceiveEvents==3,
                "two identical native packets were duplicated or content-deduplicated");
            Enqueue(epoch-1);Enqueue(epoch+1);Drain();
            Check(received.Count==3 && AdmissionTransport.ReceiveEvents==5,"old or future epoch reached the native bus");
            leaveOnCallback=true;Enqueue(epoch);Enqueue(epoch);
            int beforePolls=packetBoundaryPolls;syntheticProcessFrame++;AdmissionTransport.Update(native);
            Check(received.Count==4 && packetBoundaryQueue.Count==1 && packetBoundaryPolls==beforePolls+1 && AdmissionTransport.ReceiveEvents==6,
                "callback departure polled or dispatched the old host again");
            AdmissionTransport.Update(native);
            Check(received.Count==4 && packetBoundaryQueue.Count==1 && packetBoundaryPolls==beforePolls+1,
                "detached host drained a queued packet");
            Console.WriteLine("PASS real admitted host UpdateCore -> native ENet packet -> LAN epoch route -> native OptionIndexChosenMessage bus: one event once, two equal events twice, old/future epoch rejected, callback departure stops old queue; synthetic queue/clock/peer/registry; no live ENet or event room");
        }
        finally
        {
            packetBoundaryQueue.Clear();hostSet.Invoke(null,[null]);activeSet.Invoke(null,[false]);
            AdmissionTransport.Reset();settings.SetValue(null,previousSettings);messageCache.SetValue(null,previousCache);
            epochSet.Invoke(null,[previousEpoch]);
            Hooks.Unpatch(route,HarmonyPatchType.Prefix,Hooks.Id);
            foreach(var (target,_) in hooks)Hooks.Unpatch(target,HarmonyPatchType.Prefix,Hooks.Id);
        }
    }
}
