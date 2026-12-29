using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using HarmonyLib;
using LanCrew;
using Sts2LanCoop.Core;
using MegaCrit.Sts2.Core.Modding;
using Core = Sts2LanCoop.Mod;

static partial class Tests
{
    static int attached;
    static bool SkipSceneTree() { attached++; return false; }
    static void EntryTests(string mode)
    {
        if(mode=="menu"){ LobbyTests(); MenuHostPrecheck(); return; }
        if(mode=="protocol"){ ProtocolTests(); return; }
        if(mode is "ritsu" or "legacy") Assembly.LoadFrom(Path.GetFullPath("runtime.dll"));
        var asm = typeof(Plugin).Assembly;
        using(var stream=File.OpenRead(Path.ChangeExtension(asm.Location,".json"))){
            var manifest=ModManifest.ReadFromStream(stream,out var errors);
            Check(errors is not { Count: >0 } && manifest is { id:"LanCrew", hasDll:true, hasPck:false, affectsGameplay:false }
                && manifest.version==Plugin.Version && manifest.dependencies is not { Count: >0 }
                && asm.GetName().Version==new Version(0,8,18,0),"native manifest and release assembly");
        }
        Check(asm.GetTypes().Single(t=>t.GetCustomAttributesData().Any(a=>a.AttributeType==typeof(ModInitializerAttribute)))==typeof(Plugin),"initializer count");
        Check(!asm.GetReferencedAssemblies().Any(r=>r.Name is "sts2_lan_coop" or "Sts2LanLinux" || r.Name!.Contains("Ritsu")),"unexpected dependency");
        Hooks.Patch(AccessTools.Method(typeof(Core.LanRuntime),"Attach"),prefix:new HarmonyMethod(typeof(Tests),nameof(SkipSceneTree)));
        MethodBase[] Targets()=>Harmony.GetAllPatchedMethods().Where(m=>Harmony.GetPatchInfo(m).Owners.Contains(Plugin.Owner)).ToArray();
        if(mode is "conflict" or "legacy" or "version"){
            try { Plugin.Init(); throw new Exception("should reject"); }
            catch(InvalidOperationException ex){Check(ex.Message.Contains(mode=="version"?"5b7e59a8":"移出 mods"),"wrong rejection");}
            Check(Targets().Length==0 && attached==0,"partial startup");
            Console.WriteLine("PASS rejected "+mode);return;
        }
        var call = AccessTools.Method(typeof(ModManager),"CallModInitializer");
        Check(call.IsStatic && call.GetParameters() is [{ParameterType.Name:"Type"}], "game initializer contract");
        Check(call.Invoke(null,[typeof(Plugin)]) is true && call.Invoke(null,[typeof(Plugin)]) is true,"native initializer result");
        var targets=Targets(); int patches=0;
        Check(attached==1 && targets.Length>25 && targets.All(t=>t.Module.Assembly!=asm),"registration");
        foreach(var m in targets){
            var p=Harmony.GetPatchInfo(m);
            var own=p.Prefixes.Concat(p.Postfixes).Concat(p.Transpilers).Concat(p.Finalizers).Where(p=>p.owner==Plugin.Owner).ToArray();
            Check(own.Select(p=>p.PatchMethod).Distinct().Count()==own.Length,"duplicate "+m);
            patches+=own.Length;
        }
        foreach(var name in new[]{"NMultiplayerSubmenu._Ready","ENetHost.Update","ENetClient.Update","ENetHost.SendMessageToClient","ENetClient.SendMessageToHost","NetHostGameService.OnPacketReceived","NetClientGameService.OnPacketReceived","RunManager.OnEnded","RunLobby.AbandonRun","RunSaveManager.DeleteCurrentMultiplayerRun","GodotFileIo.RenameFile","CloudSaveStore.WriteFile","CloudSaveStore.WriteFileAsync","CloudSaveStore.OverwriteCloudWithLocal","CloudSaveStore.SyncCloudToLocal","ConnectionStats.OnHeartbeatReceived"})
            Check(targets.Any(t=>t.DeclaringType!.Name+"."+t.Name==name),name);
        var soloTargets=targets.Select(t=>t.DeclaringType!.Name+"."+t.Name).Where(name=>name.Contains("Singleplayer") || name is
            "NMainMenu.OnContinueButtonPressed" or "NMainMenu.RefreshButtons" or "NMainMenu.AbandonRun" or
            "RunSaveManager.DeleteCurrentRun" or
            "SaveManager.DeleteCurrentRun" or "NGame.ReturnToMainMenu").ToArray();
        Check(soloTargets.Length==0,"unexpected solo patches: "+string.Join(", ",soloTargets));
        if(mode=="solo"){SoloHooks();return;}
        var update=AccessTools.Method(typeof(MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetClient),"Update");
        var il=PatchProcessor.GetCurrentInstructions(update);
        Check(il.Count(i=>i.Calls(AccessTools.Method(typeof(Core.ClientPump),"Poll")))==1,"client budget not installed");
        Core.RitsuNetworkInterop.Ensure();Core.RitsuNetworkInterop.Ensure();
        AccessTools.PropertySetter(typeof(Core.LanSession),"Active").Invoke(null,[true]);
        // ReleaseInfoManager needs a running Godot instance. Stub only the version boundary here;
        // the separate version/manifest tests above still exercise real build rejection.
        Hooks.Patch(AccessTools.PropertyGetter(typeof(Core.GameBuild),"Version"),prefix:new HarmonyMethod(typeof(Tests),nameof(TestVersion)));
        var handshakeBody="STS2-handshake-payload"u8.ToArray();
        var framed=MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetPacket.FromAppMessage(handshakeBody,handshakeBody.Length-1);
        Check(framed.AsAppMessage().SequenceEqual(GameEpochWire.Wrap(Core.QuickReload.Epoch,handshakeBody[..^1])),"native partial count or handshake changed");
        var control=AdmissionWire.Encode(new(){Operation="names"});
        Check(MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetPacket.FromAppMessage(control,control.Length).AsAppMessage().SequenceEqual(control),"control packet double wrapped");
        var reservations=new SlotReservations();
        var grant=reservations.Reserve(4300,42,"guest",[1]);
        Core.AdmissionTransport.ClaimToken=grant.Token;
        var handshake=AccessTools.Method(typeof(MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetPacket),"FromHandshakeRequest");
        var requestType=handshake.GetParameters().Single().ParameterType;
        var request=System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(requestType);
        AccessTools.GetDeclaredFields(requestType).Single(f=>f.FieldType==typeof(ulong)).SetValue(request,42UL);
        var packetData=(MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetPacket)handshake.Invoke(null,[request])!;
        Check(packetData.AllBytes.Length==77 && packetData.AllBytes.AsSpan(9,4).SequenceEqual(AdmissionWire.Magic),"native claim framing");
        Check(reservations.Consume(System.Text.Encoding.ASCII.GetString(packetData.AllBytes,13,64),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(packetData.AllBytes.AsSpan(1,8))).Person==4300,"native claim identity");
        var sidecar=Harmony.GetAllPatchedMethods().Where(m=>Harmony.GetPatchInfo(m).Owners.Contains(Plugin.Owner+".ritsu-network")).ToArray();
        Check(sidecar.Length==(mode=="ritsu"?1:0),"optional interop");
        if(mode=="ritsu"){
            foreach(var packet in new[]{ChatWire.Encode(Guid.NewGuid().ToString("N"),1,"收到"),ReloadWire.Encode(new()),AdmissionWire.Encode(new())}){
                object?[] args=[packet,packet.Length];
                Check(sidecar.Single().Invoke(null,args) is false && ReferenceEquals(args[0],packet) && (int)args[1]! == packet.Length,"Ritsu trailer");
            }
        }
        UiTests(mode=="ritsu");
        Console.WriteLine($"PASS {mode} entry, {targets.Length} targets, {patches} patches, {sidecar.Length} network optional, attach={attached}");
    }
    static void ProtocolTests()
    {
        LobbyTests();
        var store=new SettingsStore("settings.json");
        var initial=store.Load();var id=initial.PlayerId;var port=initial.HostPort;var address=initial.ExternalEndpoint;
        store.Save(initial);var loaded=store.Load();
        Check(loaded.PlayerId==id && loaded.HostPort==port && loaded.ExternalEndpoint==address && loaded.RecentConnections.SequenceEqual(initial.RecentConnections),"settings round trip");
        var invite=new Endpoint("example.invalid",41234);
        Check(RoomInvite.Parse(RoomInvite.Format(invite,"v0.115.0"))==invite && RoomInvite.Parse(invite+"\r\n杀戮尖塔 2 · LAN 0.9.0-alpha.4")==invite,"invite");
        foreach(var bad in new[]{"name:65536","name:0","name:12\nother", "name:12\n杀戮尖塔 2 · LAN x\nother", "udp://host:123",new string('a',513)}) Check(RoomInvite.Parse(bad)==null,"bad invite");
        var core=new SyncMod{Id="LanCrew",Version=Plugin.Version,Fingerprint="crew",Loaded=true};
        var legacy=core with {Id="sts2_lan_coop",Version="0.9.0-alpha.4"};
        var gameplay=new SyncMod{Id="Rules",Version="2",Gameplay=true,Loaded=true,Fingerprint="rules",Dependencies=[new("Lib","")]};
        var lib=new SyncMod{Id="Lib",Loaded=true,Fingerprint="library"};
        var current=Core.ModSyncInventory.EnvironmentHash([core,gameplay,lib]);
        var ritsu=lib with {Id="STS2-RitsuLib"};
        var old=new RunEntry{ModEnvironment=current,ModProfile=[legacy,core with {Version="0.5.2",Dependencies=[new(legacy.Id,""),new(ritsu.Id,"")]},gameplay,lib,ritsu]};
        Check(!Core.ModSyncInventory.MatchesSave(old with {ModProfile=old.ModProfile[..^1]},current),"missing predecessor dependency");
        Check(Core.ModSyncInventory.MatchesSave(old,current),"legacy equivalent");
        foreach(var version in new[]{"0.6.0","0.6.1","0.6.2","0.6.3","0.7.0","0.7.1","0.8.0","0.8.1","0.8.2","0.8.3","0.8.4","0.8.5","0.8.6","0.8.7","0.8.8","0.8.9","0.8.10","0.8.11","0.8.12","0.8.13","0.8.14","0.8.15","0.8.16","0.8.17"}){
            var previous=core with {Version=version,Fingerprint="previous"};
            var save=old with {ModProfile=[previous,gameplay,lib]};
            Check(Core.ModSyncInventory.MatchesSave(save,current),version+" save migration");
            foreach(var invalid in new[]{previous with {Gameplay=true},previous with {Dependencies=[new("Lib","")]},
                previous with {Version="0.6.4"},previous with {Version="0.7.2"},previous with {Version="0.8.19"},
                previous with {Version="0.8.05"},previous with {Version="0.8.5 "},previous with {Version=version+"-rc"},previous with {Fingerprint=""}})
                Check(!Core.ModSyncInventory.MatchesSave(save with {ModProfile=[invalid,gameplay,lib]},current),"invalid historical core accepted");
            Check(!Core.ModSyncInventory.MatchesSave(save with {ModProfile=[previous,gameplay,lib with {Fingerprint="changed"}]},current)
                && !Core.ModSyncInventory.MatchesSave(save with {ModEnvironment=new string('0',64)},current),"changed evidence accepted");
            var host=new SyncProfile{Game="v0.115.0",Mods=[core,gameplay,lib]};
            var oldHost=host with {Mods=[core with {Version=version},gameplay,lib]};
            Check(!ModSyncRules.Compare(host,oldHost.Mods,host.Game).Matches &&
                !ModSyncRules.Compare(oldHost,host.Mods,host.Game).Matches,version+" mixed preflight with identical fingerprints");
            var live=new Core.SaveEnvironmentCache(()=>0);
            live.Publish(live.Begin(),save.ModProfile);
            Check(live.Digest=="","historical version published as running environment");
            live.Publish(live.Begin(),[core,gameplay,lib]);
            var updated=live.Stamp(save,save);
            Check(updated.ModProfile.First().Version==Plugin.Version && save.ModProfile.First().Version==version,"bad migration stamp");
            Fails<InvalidDataException>(()=>AdmissionWire.Decode(AdmissionWire.Encode(new(){CrewVersion=version})));
        }
        Console.WriteLine("PASS 0.6.0 through 0.6.3 and 0.7.0, 0.7.1, 0.8.0, 0.8.1, 0.8.2, 0.8.3, 0.8.4, 0.8.5, 0.8.6, 0.8.7, 0.8.8, 0.8.9, 0.8.10, 0.8.11, 0.8.12, 0.8.13, 0.8.14, 0.8.15, 0.8.16, 0.8.17 save evidence only; reject mixed live versions, altered dependencies and unknown builds");
        Check(!Core.ModSyncInventory.MatchesSave(old,Core.ModSyncInventory.EnvironmentHash([core,gameplay,lib with {Fingerprint="changed"}])) &&
            !Core.ModSyncInventory.MatchesSave(old,Core.ModSyncInventory.EnvironmentHash([core,lib])) && !Core.ModSyncInventory.MatchesSave(old with {ModProfile=[legacy with {Version="bad"},gameplay,lib]},current),"unexpected equivalence");
        Check(!Core.ModSyncInventory.MatchesSave(old with {ModProfile=[legacy,old.ModProfile[1] with {Version="9.9.9"},gameplay,lib,ritsu]},current),"unknown old version");
        Check(!Core.ModSyncInventory.MatchesSave(old with {ModEnvironment="invalid"},current),"unverified profile");
        foreach(var system in new[]{ModSyncRules.WindowsPlatform,ModSyncRules.LinuxPlatform}){
            var profile=new SyncProfile{Platform=system,Game="v0.115.0",Mods=[core,gameplay,lib]};
            Check(ModSyncRules.Compare(profile,[core,gameplay,lib],profile.Game).Matches,"profile");
            Check(!ModSyncRules.Compare(profile,[core with {Fingerprint="changed"},gameplay,lib],profile.Game).Matches,"core mismatch");
            Check(!ModSyncRules.Compare(profile,[core,gameplay,lib],"v0.114.0").Matches,"game mismatch");
        }
        int profiles=0;
        if(Directory.Exists("profile")) foreach(var file in Directory.EnumerateFiles("profile")){
            var entry=JsonSerializer.Deserialize<RunEntry>(Plugin.ReadSyncJson(file))!;
            if(entry.ModEnvironment.Length==0 || !entry.ModProfile.Any(m=>m.Id==legacy.Id))continue;
            var migrated=entry.ModProfile.Where(m=>m.Id is not ("LanCrew" or "sts2_lan_coop" or "Sts2LanLinux")).Append(core);
            Check(Core.ModSyncInventory.MatchesSave(entry,Core.ModSyncInventory.EnvironmentHash(migrated)),"legacy site profile "+profiles);profiles++;
        }
        Check(!Directory.Exists("profile") || profiles>0,"no site profiles");
        Console.WriteLine($"PASS settings, FRP invite, mod profile equivalence, site profiles={profiles}");
        foreach(var platform in new[]{"Linux","Windows"}) Loopback(platform,platform=="Linux"?"Windows":"Linux",id);
    }
    static void Loopback(string platform,string peer,ulong person)
    {
        var kind=LanPlatform.Parse(platform);
        Check(LanPlatform.CanJoin(kind)&&LanPlatform.CanHost(kind)&&LanPlatform.CanQuickReload(kind)&&LanPlatform.CanSyncMods(kind)==(platform=="Windows"),"capabilities");
        using var host=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        using var client=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        host.Client.ReceiveTimeout=client.Client.ReceiveTimeout=1500;
        byte[] Exchange(byte[] bytes,bool fromHost=false){
            var src=fromHost?host:client;var dest=fromHost?client:host;
            src.Send(bytes,(IPEndPoint)dest.Client.LocalEndPoint!);
            IPEndPoint remote=new(IPAddress.Any,0);var result=dest.Receive(ref remote);
            Check(remote.Equals(src.Client.LocalEndPoint),"sender");return result;
        }
        var room=new AdmissionMessage{Session=Guid.NewGuid().ToString("N"),Adventure=Guid.NewGuid().ToString("N"),Checkpoint=new string('B',64),EnvironmentHash=new string('E',64),Revision=Guid.NewGuid().ToString("N"),Resume=true,Count=2,Slots=[new(){NativeId=1},new(){NativeId=42}],Occupied=["1"],NativeMessages=["A"],Capabilities=new(){Platform=platform,ReloadVersion=3}};
        var info=AdmissionWire.Decode(Exchange(AdmissionWire.Encode(room),true));
        SavedRoleChoice.Validate(info);Check(SavedRoleChoice.CanSelect(info,42)&&!SavedRoleChoice.CanSelect(info,1),"role selection");
        var request=new AdmissionMessage{Operation="reserve",Name="Test",Session=room.Session,Revision=room.Revision,Adventure=room.Adventure,Checkpoint=room.Checkpoint,EnvironmentHash=room.EnvironmentHash,Person=person,Slot=42,NativeMessages=["A"],Capabilities=new(){Platform=peer,ReloadVersion=3}};
        var now=DateTimeOffset.UtcNow;var slots=new SlotReservations(()=>now);
        var req=AdmissionWire.Decode(Exchange(AdmissionWire.Encode(request)));
        var owner=person==9001?9002UL:9001UL;
        var grant=Core.AdmissionTransport.Reserve(req,room,[1],new Dictionary<ulong,ulong>(),slots,owner);
        var received=AdmissionWire.Decode(Exchange(AdmissionWire.Encode(grant),true));
        Core.LanSession.ValidateGrant(info,received,42,person);
        Fails<InvalidDataException>(()=>Core.LanSession.ValidateGrant(info,received with {Slot=43},42,person));
        Fails<InvalidOperationException>(()=>Core.AdmissionTransport.Reserve(req with {Person=person+1},room,[1],new Dictionary<ulong,ulong>(),slots,owner));
        Fails<InvalidOperationException>(()=>Core.AdmissionTransport.Reserve(req,room,[1,99],new Dictionary<ulong,ulong>{{99,person}},slots,owner));
        Fails<InvalidOperationException>(()=>Core.AdmissionTransport.Reserve(req with {Session="stale"},room,[1],new Dictionary<ulong,ulong>(),slots,owner));
        Fails<InvalidOperationException>(()=>Core.AdmissionTransport.Reserve(req,room,[1],new Dictionary<ulong,ulong>(),slots,owner));
        Fails<InvalidOperationException>(()=>slots.Consume("unknown",42));
        Fails<InvalidOperationException>(()=>slots.Consume(received.Token,43));
        var seated=slots.Consume(received.Token,42);
        Check(seated.Person==person && seated.Capabilities.CanReload && info.Capabilities.CanReload,"seat identity");
        Fails<InvalidOperationException>(()=>slots.Consume(received.Token,42));
        var expired=slots.Reserve(person,42,"guest",[1]);now=now.AddSeconds(31);Fails<InvalidOperationException>(()=>slots.Consume(expired.Token,42));
        Fails<InvalidDataException>(()=>AdmissionWire.Decode(Exchange(AdmissionWire.Encode(req with {Protocol=5}))));
        Fails<InvalidDataException>(()=>AdmissionWire.Decode(Exchange(AdmissionWire.Encode(req with {CrewVersion="0.5.2"}))));
        Check(!(info.Capabilities with {ReloadVersion=2}).CanReload,"old SL");
        var bytes=RandomNumberGenerator.GetBytes(ReloadWire.ChunkSize+123);
        var frame=new ReloadFrame{Session=info.Session,Operation="begin",Slots=[1,42],Epoch=1,Length=bytes.Length,Digest=Convert.ToHexString(SHA256.HashData(bytes))};
        var start=ReloadWire.Decode(Exchange(ReloadWire.Encode(frame),true));
        var download=new ReloadDownload(start.Length,start.Digest);
        foreach(var (data,i) in bytes.Chunk(ReloadWire.ChunkSize).Select((d,i)=>(d,i))){
            var chunk=ReloadWire.Decode(Exchange(ReloadWire.Encode(frame with {Operation="chunk",Index=i,Data=data}),true));
            download.Add(chunk.Index,chunk.Data);
        }
        Check(download.Complete().SequenceEqual(bytes),"SL transfer");
        Fails<InvalidDataException>(()=>ReloadWire.Decode(Exchange(ReloadWire.Encode(frame with {Version=2}))));
        var chat=Exchange(ChatWire.Encode(info.Session,1,"收到"));
        Check(ChatWire.Valid(chat,info.Session,1)&&!ChatWire.Valid(chat,info.Session,2)&&!ChatWire.Valid(chat,Guid.NewGuid().ToString("N"),1),"chat room/epoch");
        Console.WriteLine($"PASS UDP {platform} host, {peer} client: role claim, spoof rejection, SL and chat wire");
    }
}
