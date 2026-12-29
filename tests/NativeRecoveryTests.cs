using HarmonyLib;
using System.Collections;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static bool OutsideEditor()=>false;
    static bool TestPeerVersion(ref PeerVersionInfo __result){__result=new(){version="v0.115.0"};return false;}
    static string resumeScope="fixture";
    static bool ResumeScope(ref string __result){__result=resumeScope;return false;}
    static void NativeRecovery()
    {
        Hooks.Patch(AccessTools.Method(typeof(PeerVersionInfo),"LocalDefault"),prefix:new HarmonyMethod(typeof(Tests),nameof(TestPeerVersion)));
        Hooks.Patch(AccessTools.Method(typeof(MegaCrit.Sts2.Core.Logging.Logger),"GetIsRunningFromGodotEditor"),prefix:new HarmonyMethod(typeof(Tests),nameof(OutsideEditor)));
        Console.WriteLine("constructing service without engine globals");
        var host=GameBuild.Host();
        var flow=GameBuild.Join(new ENetClientConnectionInitializer(2,"127.0.0.1",12345));
        var client=GameBuild.Service(flow);
        Check(client is NetClientGameService && host is NetHostGameService,"native host and JoinFlow");
        Console.WriteLine("PASS native host and JoinFlow constructors");
        var save=new SerializableRun { SchemaVersion=1,StartTime=3456,SaveTime=4000,SerializableOdds=new(),
            SerializableSharedRelicGrabBag=new(),SerializableRng=new(){Seed="RECOVERY"},ExtraFields=new(),
            Players=[Player(1),Player(2),Player(3)] };
        static SerializablePlayer Player(ulong slot)=>new(){NetId=slot,CharacterId=new ModelId("CHARACTER","IRONCLAD"),
            CurrentHp=53,MaxHp=70,MaxEnergy=3,Gold=120,Rng=new(),Odds=new(),RelicGrabBag=new(),ExtraFields=new(),UnlockState=new()};
        AccessTools.Field(typeof(NetHostGameService),"_netHost").SetValue(host,new MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetHost(host));
        var lobby=new LoadRunLobby(host,GameBuild.ReloadListener(_=>{}),save);
        GameBuild.AddReloadPlayers(lobby,[1,2,3]);
        Check(GameBuild.Connected(lobby).SetEquals([1UL,2UL,3UL]) && lobby.PlayerCount==3 && lobby.IsAboutToBeginGame(),"native lobby roster");
        Console.WriteLine("PASS LoadRunLobby players");
        var cache=typeof(ModelIdSerializationCache);
        var entries=(List<string>)AccessTools.Field(cache,"_netIdToEntryNameMap").GetValue(null)!;
        ((Dictionary<string,int>)AccessTools.Field(cache,"_entryNameToNetIdMap").GetValue(null)!).Add("IRONCLAD",entries.Count);
        entries.Add("IRONCLAD");
        AccessTools.PropertySetter(cache,"EntryIdBitSize").Invoke(null,[8]);
        AccessTools.Field(cache,"_initialized").SetValue(null,true);
        var writer=new PacketWriter{WarnOnGrow=false};save.Serialize(writer);
        var reader=new PacketReader();reader.Reset(writer.Buffer[..writer.BytePosition]);
        var received=new SerializableRun();received.Deserialize(reader);
        Check(reader.BitPosition==writer.BitPosition && SavedLobby.Digest(received)==SavedLobby.Digest(save),"native round trip digest");
        Console.WriteLine($"PASS native run round trip {writer.BitPosition} bits");
        lobby.CleanUp(false);flow.CancelToken.Dispose();
        Test("native disconnect, immediate release, manual late join/takeover and saved-lobby quorum",c=>NativeInterruption(c,host,save,received,writer.Buffer[..writer.BytePosition]));
        DepartureTests();
        ClientDisconnectEvents();
        Test("three-player consecutive losses, partial and full return, fresh countdown only",_=>SequentialLosses(false));
        Test("four-player run: three consecutive guest departures all release; no countdown through partial returns",_=>SequentialLosses(true));
    }

    static void SequentialLosses(bool fourth){
        var service=GameBuild.Host();
        var transport=new ENetHost(service);
        AccessTools.Field(typeof(NetHostGameService),"_netHost").SetValue(service,transport);
        AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[service]);
        AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);
        SetField("watched",service);SetField("autoRebuild",true);
        LanCrew.Plugin.Interruption? current=null;
        service.ClientDisconnected+=(slot,_)=>current=Invoke<LanCrew.Plugin.Interruption?>("TrackLoss",slot);
        try{
            ENetPacketPeer Admit(ulong id){var p=AddPeer(service,id);AdmissionTransport.Register(new SlotReservations().Reserve(8100+id,id,"crew",[1]),p);AdmissionTransport.Names[id.ToString()]="crew";return p;}
            var two=Admit(2);var three=Admit(3);var four=fourth?Admit(4):null;
            NativePeerCleanup.Disconnected(transport,two);
            var first=current!;
            Check(first.Automatic && Invoke<bool>("StillMissing",first),"first countdown unavailable");
            SetField("pendingPrompt",first);
            NativePeerCleanup.Disconnected(transport,three);
            if(four!=null)NativePeerCleanup.Disconnected(transport,four);
            Check(!transport.ConnectedPeerIds.Any() && AdmissionTransport.Names.Count==0,"all departed slots must be free");
            Invoke("CheckReturn");
            Check(current==null && Field<object?>("pendingPrompt")==null && Field<object?>("interruption")==null &&
                Invoke<bool>("get_disconnected") && !Invoke<bool>("StillMissing",first),"continued old countdown");
            two=Admit(2);Invoke("CheckReturn");
            Check(Invoke<bool>("get_disconnected") && Field<object?>("interruption")==null,"partial return cleared episode");
            Admit(3);Invoke("CheckReturn");
            if(four!=null){Check(Invoke<bool>("get_disconnected"),"two of three returns cleared episode");Admit(4);Invoke("CheckReturn");}
            Check(!Invoke<bool>("get_disconnected") && Field<bool>("autoRebuild"),"full return did not restore toggle");
            NativePeerCleanup.Disconnected(transport,two);
            Check(current?.Automatic==true && Invoke<bool>("StillMissing",current) && !Invoke<bool>("StillMissing",first),
                "same slot did not get an independent countdown");
        }finally{
            Invoke("Unwatch");
            AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[false]);
            AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[null]);
            AdmissionTransport.Reset();
        }
        Check(!Invoke<bool>("get_disconnected") && !Field<bool>("autoRebuild"),"room change retained episode");
    }

    // No native sockets in this process. Inject a managed peer at the ENet boundary
    // and use the game's real HandleTransportDisconnect, service event and roster.
    static ENetPacketPeer AddPeer(NetHostGameService service,ulong slot)
    {
        var peer=(ENetPacketPeer)RuntimeHelpers.GetUninitializedObject(typeof(ENetPacketPeer));
        GC.SuppressFinalize(peer);
        var connections=(IList)AccessTools.Field(typeof(ENetHost),"_connectedPeers").GetValue(service.NetHost)!;
        var type=connections.GetType().GetGenericArguments()[0];
        var connection=Activator.CreateInstance(type)!;
        AccessTools.Field(type,"peer").SetValue(connection,peer);
        AccessTools.Field(type,"netId").SetValue(connection,slot);
        connections.Add(connection);
        service.HandshakeSucceeded(slot,service.LocalVersion);
        return peer;
    }
    static void NativeInterruption(RunCatalog catalog,NetHostGameService old,SerializableRun original,SerializableRun received,byte[] bytes)
    {
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStorage),"Scope"),prefix:new HarmonyMethod(typeof(Tests),nameof(ResumeScope)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(SaveLibrary),"Catalog"),prefix:new HarmonyMethod(typeof(Tests),nameof(TestCatalog)));
        const ulong owner=9100;
        var env=ModSyncInventory.Saves;
        env.Publish(env.Begin(),[TestCore]);
        var roster=original.Players.Select(p=>p.NetId).ToArray();
        var entry=catalog.Commit(env.Stamp(new RunEntry{Owner=owner,Name="checkpoint",PlayerCount=3,
            Slots=roster.Select(id=>new SlotSummary{NativeId=id}).ToList()},null),bytes);
        void Host(NetHostGameService? service){
            AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[service]);
            AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[service!=null]);
            AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[entry]);
            AccessTools.PropertySetter(typeof(LanSession),"ResumeEntry").Invoke(null,[service==null?null:entry]);
        }
        AccessTools.Field(typeof(LanSession),"_settings").SetValue(null,new LanSettings{PlayerId=owner});
        AdmissionTransport.Reset();Host(old);
        var originalRoom=AdmissionTransport.Session;
        var originalSlots=new SlotReservations();
        var grant=originalSlots.Reserve(8002,2,"crew",[1],new(){Platform="Linux",ReloadVersion=3});
        var peer=AddPeer(old,2);AddPeer(old,3);
        var ledger=(AdmissionPeers<ENetPacketPeer>)AccessTools.Field(typeof(AdmissionTransport),"Peers").GetValue(null)!;
        Check(ledger.Connect(peer,0),"initial ledger connection");ledger.Admit(peer,2,1);
        AdmissionTransport.Register(originalSlots.Consume(grant.Token,2),peer);AdmissionTransport.Names["2"]="crew";
        var transport=(ENetHost)old.NetHost!;
        int callbacks=0;
        old.ClientDisconnected+=(id,error)=>{
            callbacks++;Check(id==2 && RoomDeparture.Unexpected(error),"wrong disconnect callback");
            Check(AdmissionTransport.OnlineGuest(id)==null && AdmissionTransport.ReloadGuest(id)==null && AdmissionTransport.Name(id)==null,"disconnect retained identity");
        };
        var records=(IList)AccessTools.Field(typeof(ENetHost),"_receivedHandshakes").GetValue(transport)!;
        var pending=Activator.CreateInstance(records.GetType().GetGenericArguments()[0])!;
        var connections=(IList)AccessTools.Field(typeof(ENetHost),"_connectedPeers").GetValue(transport)!;
        AccessTools.Field(pending.GetType(),"conn").SetValue(pending,connections[0]);records.Add(pending);
        NativePeerCleanup.Disconnected(transport,peer);NativePeerCleanup.Disconnected(transport,peer);
        Check(records.Count==0 && callbacks==1 && old.ConnectedPeers.Count==1 && !transport.ConnectedPeerIds.Contains(2UL) && !ledger.Active(peer),"stale native connection/handshake");
        SetField("watched",old);var lost=Invoke<LanCrew.Plugin.Interruption>("TrackLoss",2UL);
        Check(Invoke<bool>("StillMissing",lost),"disconnect not recognized");
        var replacement=AddPeer(old,2);
        Check(!Invoke<bool>("StillMissing",lost),"online player still scheduled for rebuild");
        Invoke("CheckReturn");Check(!Invoke<bool>("get_disconnected") && Field<object?>("interruption")==null,"returned peer still missing");SetField("watched",null);
        Check(ledger.Connect(replacement,2),"reconnect blocked");ledger.Admit(replacement,2,3);
        AdmissionTransport.Register(originalSlots.Reserve(8111,2,"new",[1]),replacement);
        NativePeerCleanup.Disconnected(transport,peer);
        Check(callbacks==1 && ledger.Active(replacement) && transport.ConnectedPeerIds.Contains(2UL) && AdmissionTransport.OnlineGuest(2)?.Person==8111,"old peer removed replacement");
        // A native removal (e.g. a kick) may leave no second transport event. A different peer is already in its slot.
        var retired=connections[connections.Count-1]!;AccessTools.Field(pending.GetType(),"conn").SetValue(pending,retired);records.Add(pending);
        var successor=Blank<ENetPacketPeer>();var rebound=Activator.CreateInstance(retired.GetType())!;
        AccessTools.Field(rebound.GetType(),"netId").SetValue(rebound,2UL);AccessTools.Field(rebound.GetType(),"peer").SetValue(rebound,successor);
        connections[connections.Count-1]=rebound;AdmissionTransport.Names["2"]="outdated";
        Check(AdmissionTransport.OnlineGuest(2)==null,"new transport mistaken for the old claimant");
        AdmissionTransport.Reconcile(transport);Check(!ledger.Active(replacement) && AdmissionTransport.Name(2)==null && records.Count==0 && transport.ConnectedPeerIds.Contains(2UL),"silent native removal not reclaimed");
        NativePeerCleanup.Disconnected(transport,replacement);Check(NativePeerCleanup.Owns(transport,2,successor),"late cleanup removed new transport");
        Console.WriteLine("PASS native disconnect releases identity, capabilities, names and handshake before callback; duplicate and same-slot old peer ignored");
        AdmissionTransport.Reset();var next=GameBuild.Host();
        AccessTools.Field(typeof(NetHostGameService),"_netHost").SetValue(next,new ENetHost(next));
        Host(next);var room=AdmissionTransport.Session;
        var saved=AdmissionTransport.Saved=new SavedLobby(room,entry,original,env.Digest,resumeScope);
        var info=new AdmissionMessage{Session=room,Adventure=entry.Id,Checkpoint=saved.Checkpoint,EnvironmentHash=saved.Environment,
            Resume=true,Revision=entry.Revision,Slots=entry.Slots,Count=3,NativeMessages=["A"],Occupied=["1"],Capabilities=new(){Platform="Linux",RunStateVersion=1}};
        var now=DateTimeOffset.UtcNow;var reservations=new SlotReservations(()=>now);
        var people=(Dictionary<ulong,ulong>)AccessTools.Field(typeof(AdmissionTransport),"People").GetValue(null)!;
        var occupied=AccessTools.Method(typeof(AdmissionTransport),"Occupied").CreateDelegate<Func<IEnumerable<ulong>>>();
        AdmissionMessage Wire(AdmissionMessage msg)=>AdmissionWire.Decode(AdmissionWire.Encode(msg));
        AdmissionMessage Issue(AdmissionMessage request)=>Wire(AdmissionTransport.Reserve(Wire(request),info,occupied().Append(1UL).ToArray(),people,reservations,owner));
        var lobby=new LoadRunLobby(next,GameBuild.ReloadListener(_=>{}),original);
        GameBuild.AddReloadPlayers(lobby,roster);
        Check(!AdmissionTransport.CanResume(lobby),"empty room started");lobby.CleanUp(false);
        now=now.AddHours(3); // No room/ticket deadline; every explicit reserve still gets its own 30s TTL.
        foreach(var slot in roster.Skip(1)){
            ulong person=slot==2?8002UL:9099UL; // An original and a substitute, neither has an old-room credential.
            var req=new AdmissionMessage{Session=room,Adventure=entry.Id,Checkpoint=saved.Checkpoint,EnvironmentHash=saved.Environment,
                Revision=entry.Revision,Operation="reserve",Name="manual",Person=person,Slot=slot,NativeMessages=["A"]};
            foreach(var bad in new[]{req with{Session=originalRoom},req with{Revision="stale"},req with{Adventure=Guid.NewGuid().ToString("N")},
                    req with{Checkpoint=new string('A',64)},req with{EnvironmentHash="wrong"},req with{Person=owner}})Fails<InvalidOperationException>(()=>Issue(bad));
            Fails<InvalidDataException>(()=>Issue(req with{Slot=1}));Fails<InvalidDataException>(()=>Issue(req with{NativeMessages=["B"]}));
            Check(!reservations.ReservedSlots.Any(),"rejection leaked a reservation");
            var fresh=Issue(req);LanSession.ValidateGrant(info,fresh,slot,person);
            foreach(var bad in new[]{fresh with{Slot=1},fresh with{Person=person+1},fresh with{Token=""},fresh with{Adventure="wrong"},
                fresh with{Session=originalRoom},fresh with{Revision="bad"},fresh with{Checkpoint=new string('0',64)},fresh with{Count=2},fresh with{EnvironmentHash="bad"},
                fresh with{Slots=[new(){NativeId=1},new(){NativeId=2},new(){NativeId=4}]},fresh with{NativeMessages=["B"]},fresh with{Capabilities=new()}})
                Fails<InvalidDataException>(()=>LanSession.ValidateGrant(info,bad,slot,person));
            var profile=new JoinProfile(fresh.Session,env.Digest,env.Digest);
            received.Players[0].Gold++;Fails<InvalidDataException>(()=>SavedLobby.CheckReceived(fresh,received,profile,env.Digest));received.Players[0].Gold--;
            Fails<InvalidDataException>(()=>SavedLobby.CheckReceived(fresh,received,profile,new string('0',64)));
            Fails<InvalidDataException>(()=>SavedLobby.CheckReceived(fresh,received,profile with{HostEnvironment=new string('0',64)},env.Digest));
            var mobile=profile with{LocalEnvironment=new string('1',64)};
            SavedLobby.CheckReceived(fresh,received,mobile,mobile.LocalEnvironment); // independent runtime/verified-host evidence
            Fails<InvalidDataException>(()=>SavedLobby.CheckReceived(fresh with{Capabilities=new(){Platform="Android"},EnvironmentHash=new string('2',64)},received,mobile,mobile.LocalEnvironment));
            SavedLobby.CheckReceived(fresh,received,profile,env.Digest);
            Fails<InvalidOperationException>(()=>reservations.Consume(new string('0',64),slot));
            var gone=Blank<ENetPacketPeer>();var claim=reservations.Consume(fresh.Token,slot);
            AdmissionTransport.Register(claim,gone);Fails<InvalidOperationException>(()=>reservations.Consume(fresh.Token,slot));
            Fails<InvalidOperationException>(()=>Issue(req)); // consumed, but native peer not yet available
            NativePeerCleanup.Disconnected((ENetHost)next.NetHost!,gone);
            Check(!people.ContainsKey(slot) && !occupied().Contains(slot),"pre-native disconnect retained consumed slot");
            fresh=Issue(req);claim=reservations.Consume(fresh.Token,slot);
            Check(!AdmissionTransport.CanResume(lobby),"incomplete peers started");
            AdmissionTransport.Register(claim,AddPeer(next,slot));NativePeerCleanup.Disconnected((ENetHost)next.NetHost!,gone);
            Check(AdmissionTransport.OnlineGuest(slot)?.Person==person,"late pending-disconnect cleared replacement");
        }
        lobby=new LoadRunLobby(next,GameBuild.ReloadListener(_=>{}),original);GameBuild.AddReloadPlayers(lobby,roster);
        NativePeerCleanup.Disconnected(transport,replacement);Check(callbacks==1 && next.ConnectedPeers.Count==2 && people.Count==2,"late old-room event");
        foreach(var wrong in new[]{entry with {Owner=owner+1},entry with{Revision=Guid.NewGuid().ToString("N")},entry with{PayloadHash="altered"}}){
            AccessTools.PropertySetter(typeof(LanSession),"ResumeEntry").Invoke(null,[wrong]);Check(!AdmissionTransport.CanResume(lobby),"changed save/owner started");
        }
        Host(next);resumeScope="other";Check(!AdmissionTransport.CanResume(lobby),"changed profile started");resumeScope="fixture";
        AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[entry with{Revision="other"}]);Check(!AdmissionTransport.CanResume(lobby),"changed active save started");
        Host(next);AdmissionTransport.AcceptHost(originalRoom);Check(!AdmissionTransport.CanResume(lobby),"changed session started");AdmissionTransport.AcceptHost(room);
        original.Players[0].Gold++;Check(!AdmissionTransport.CanResume(lobby),"digest mismatch started");original.Players[0].Gold--;
        people[2]=people[3];Check(!AdmissionTransport.CanResume(lobby),"duplicate identity started");people[2]=8003;Check(!AdmissionTransport.CanResume(lobby),"changed admission identity started");people[2]=8002;
        var trusted=AccessTools.PropertySetter(typeof(RunStateTrust),"Trusted");trusted.Invoke(null,[false]);Check(!AdmissionTransport.CanResume(lobby),"divergence started");trusted.Invoke(null,[true]);
        env.Publish(env.Begin(),[TestCore,TestCore with{Id="Extra",Gameplay=true}]);Check(!AdmissionTransport.CanResume(lobby),"changed environment started");env.Publish(env.Begin(),[TestCore]);
        var players=(IList)AccessTools.Property(lobby.GetType(),"Players").GetValue(lobby)!;var p=players[1]!;
        var ready=AccessTools.Field(p.GetType(),"isReady");ready.SetValue(p,false);players[1]=p;
        Check(!AdmissionTransport.CanResume(lobby),"unready started");ready.SetValue(p,true);players[1]=p;
        var scan=env.Begin();var scanGate=new TaskCompletionSource<List<SyncMod>>();
        AccessTools.Field(typeof(ModSyncInventory),"_latest").SetValue(null,scanGate.Task);
        var delayed=AdmissionTransport.ConfirmResume(lobby);Check(!delayed.IsCompleted,"did not wait for a fresh mod snapshot");
        var guest=AdmissionTransport.OnlineGuest(2)!;AdmissionTransport.Register(new SlotReservations().Reserve(guest.Person,2,guest.Name,[1]),guest.Peer);
        env.Publish(scan,[TestCore]);scanGate.SetResult([TestCore]);Check(!delayed.GetAwaiter().GetResult(),"late ready after replaced admission");
        var file=FileAt(catalog,entry,"native-run.save");var stamp=File.GetLastWriteTimeUtc(file);var corrupt=bytes.ToArray();corrupt[0]^=1;
        File.WriteAllBytes(file,corrupt);File.SetLastWriteTimeUtc(file,stamp);
        Check(!AdmissionTransport.ConfirmResume(lobby).GetAwaiter().GetResult() && saved.CheckFailed,"same-size disk replacement started");
        File.WriteAllBytes(file,bytes);ManifestAs(catalog,entry with{Revision=Guid.NewGuid().ToString("N")});
        Check(!AdmissionTransport.ConfirmResume(lobby).GetAwaiter().GetResult(),"on-disk manifest changed while lobby waiting");
        ManifestAs(catalog,entry);
        Check(AdmissionTransport.ConfirmResume(lobby).GetAwaiter().GetResult() && !AdmissionTransport.CanResume(lobby),"complete quorum must start once");
        Check(catalog.ReadPayload(entry).SequenceEqual(bytes),"manual rejoin changed checkpoint");
        Console.WriteLine("PASS regular reserve after +3h, pre-native loss releases immediately, original + substitute, tampered grant/save/identity/version rejected; actual native ready flag required; one launch");
        lobby.CleanUp(false);Host(null);AdmissionTransport.Reset();
    }
}
