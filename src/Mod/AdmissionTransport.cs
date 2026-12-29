using System.Diagnostics;
using System.Buffers.Binary;
using System.Text;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.addons.mega_text;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Control traffic shares the game's UDP port but never enters its INetMessage registry.
internal static class AdmissionTransport
{
    public static string Session { get; private set; } = "";
    public static string? ClaimToken { get; set; }
    public static Dictionary<string, string> Names { get; private set; } = [];
    private static SlotReservations _reservations = new();
    private static readonly Dictionary<ulong, ulong> People = [];
    internal sealed record Guest(ulong Person,string Name,PeerCapabilities Capabilities,ENetPacketPeer? Peer);
    private static readonly Dictionary<ulong, Guest> Admitted = [];
    internal static SavedLobby? Saved { get; set; }
    internal static async Task<bool> ConfirmResume(LoadRunLobby lobby)
    {
        var room=Session;var saved=Saved;var host=LanSession.HostedService;
        try {
            if(saved==null || host==null || !ReferenceEquals(lobby.NetService,host) || !lobby.IsAboutToBeginGame() || LanSession.ResumeEntry is not {} entry)return false;
            saved.CheckFailed=false;
            var catalog=SaveLibrary.Catalog;
            var before=GameBuild.Connected(lobby).Where(id=>id!=1).ToDictionary(id=>id,OnlineGuest);
            if(before.Values.Any(guest=>guest==null))return false;
            bool Current()=>room==Session && ReferenceEquals(saved,Saved) && ReferenceEquals(host,LanSession.HostedService) &&
                before.All(p=>ReferenceEquals(p.Value,OnlineGuest(p.Key)));
            // There is no lobby deadline. Refresh stale mod evidence and verify the pinned revision on disk;
            // a changed room, revision or peer must never inherit a pending ready decision.
            await ModSyncInventory.EnsureFresh();
            if(!Current())return false;
            await Task.Run(()=>catalog.VerifyCurrentPayload(entry));
            return Current() && catalog.RootPath==SaveLibrary.Catalog.RootPath && RunCatalog.SameRevision(entry,catalog.Read(entry.Id)) && CanResume(lobby);
        } catch(Exception ex) {
            if(saved!=null && room==Session && ReferenceEquals(saved,Saved))saved.CheckFailed=true;
            Console.Error.WriteLine("[LanCrew] 续玩复核未通过："+ex.GetType().Name);return false;
        }
    }
    internal static bool CanResume(LoadRunLobby lobby)
    {
        var connected=GameBuild.Connected(lobby);
        if(lobby.PlayerCount!=lobby.Run.Players.Count || connected.Count!=lobby.PlayerCount || !connected.SetEquals(lobby.Run.Players.Select(p=>p.NetId)))return false;
        try {
            var owner=LanSession.Settings.PlayerId;
            var service=LanSession.HostedService;
            if(service?.NetHost is not {} host || !ReferenceEquals(lobby.NetService,service) || !lobby.IsAboutToBeginGame() ||
               LanSession.ResumeEntry?.Owner!=owner || SaveLibrary.ActiveEntry is not {} active || !RunCatalog.SameRevision(active,LanSession.ResumeEntry) ||
               !host.ConnectedPeerIds.Append(1UL).ToHashSet().SetEquals(connected) ||
               !AdmissionIdentity.Complete(connected,People,owner) || connected.Any(id=>id!=1 &&
                   (OnlineGuest(id) is not {} guest || guest.Person!=People[id]))) return false;
            return Saved?.Start(Session,LanSession.ResumeEntry,ModSyncInventory.LastEnvironment,lobby.Run,RunStateTrust.Trusted,RunStorage.Scope)==true;
        }catch(Exception e){ Warn(e); return false; }
    }
    internal static ulong[] ReloadPeople(IEnumerable<ulong> slots)
    {
        var ids = slots.Order().ToArray();
        var owner = LanSession.Settings.PlayerId;
        if (!AdmissionIdentity.Complete(ids, People, owner) || ids[0] != 1 ||
            ids.Skip(1).Any(id => !Admitted.TryGetValue(id, out var grant) || grant.Person != People[id]))
            throw new InvalidOperationException("玩家身份与入房记录不符，请重新组队。");
        return ids.Select(id => id == 1 ? owner : People[id]).ToArray();
    }
    internal static Guest? OnlineGuest(ulong sender)=>LanSession.HostedService?.NetHost is ENetHost host &&
        Admitted.TryGetValue(sender,out var guest) && NativePeerCleanup.Owns(host,sender,guest.Peer) ? guest : null;
    internal static Guest? ReloadGuest(ulong sender) =>
        sender>1 && Admitted.TryGetValue(sender,out var grant) && People.GetValueOrDefault(sender)==grant.Person &&
        grant.Capabilities.CanReload ? grant : null;
    public static string? ReloadBlockReason(IEnumerable<ulong> slots) => slots.Where(id => id != 1)
        .Any(id => !Admitted.TryGetValue(id, out var guest) || !guest.Capabilities.CanReload)
            ? "有玩家未声明支持全员SL协议3，请统一版本并重新入房。" : null;
    private static readonly AdmissionPeers<ENetPacketPeer> Peers = new();
    private static ReceiveBudget _budget;
    private static bool _updating;
    private static long _nextWarning, _nextReconcile;
    private static byte[]? _namesPacket;
    private static string? _hostName;
    internal static int BudgetHits, Rejected;
    private static readonly List<(ENetPacketPeer Peer, Task Task)> Handshakes=[];
    private static ulong _lastBroadcast;
    private static WaitPulse _pulse=new();
    internal static void PublishWait(ulong slot,ulong now)
    {
        if(LanSession.HostedService?.NetHost is not ENetHost host ||
            _pulse.Send(Session,QuickReload.Epoch,slot,now) is not {} packet)return;
        foreach(var id in host.ConnectedPeerIds.ToArray()){
            if(id==slot)continue; // Do not fill the interrupted player's queue with wait notices.
            try{host.SendMessageToClient(id,packet,packet.Length,NetTransferMode.Unreliable);}
            catch(Exception ex){Warn(ex);}
        }
    }
    internal static void AcceptWait(ReadOnlySpan<byte> packet,ulong now)=>
        _pulse.Receive(packet,Session,QuickReload.Epoch,LanSession.LocalId,now);
    internal static ulong TeamWait(ulong now)=>_pulse.Current(QuickReload.Epoch,now);
    private static int _emptyPackets;
    internal static int Updates, ConnectEvents, DisconnectEvents, ReceiveEvents;
    internal static readonly AccessTools.FieldRef<ENetHost,ENetConnection?> Connection = AccessTools.FieldRefAccess<ENetHost,ENetConnection?>("_connection");
    private static readonly Action<ENetHost,ENetServiceData> Receive = AccessTools.Method(typeof(ENetHost), "HandlePacketReceived").CreateDelegate<Action<ENetHost,ENetServiceData>>();
    private static readonly Func<ENetHost,ENetPacketPeer,Task> Handshake = AccessTools.Method(typeof(ENetHost), "DoClientHandshake").CreateDelegate<Func<ENetHost,ENetPacketPeer,Task>>();

    public static void Reset()
    {
        ClientPump.Reset();OutboundBatch.Reset();TransportObservation.Reset();
        Saved=null;Admitted.Clear();RoomDeparture.Reset();
        Session = Guid.NewGuid().ToString("N"); ClaimToken = null; Names = [];
        _reservations = new(); Peers.Clear(); People.Clear(); _lastBroadcast = 0; _pulse=new(); _emptyPackets = 0;
        _hostName=null; _namesPacket=null; _budget=default; _nextReconcile=0;
        BudgetHits=Rejected=Updates=ConnectEvents=DisconnectEvents=ReceiveEvents=0;
        foreach(var item in Handshakes) Observe(item.Task);
        Handshakes.Clear();
        ModSyncTransport.Reset();
        NativeMessageCompatibility.Reset();
    }
    public static void SetNames(Dictionary<string, string> names)
    {
        var changed = Names.Count != names.Count || names.Any(p => Names.GetValueOrDefault(p.Key) != p.Value);
        if (changed) _namesPacket=null;
        Names = names;
        if (changed && Engine.GetMainLoop() is SceneTree tree) RefreshNames(tree.Root);
    }
    private static void RefreshNames(Node node)
    {
        ulong? id = node switch
        {
            NRemoteLobbyPlayer lobby when lobby.IsNodeReady() => lobby.PlayerId,
            NMultiplayerPlayerState state when state.IsNodeReady() => state.Player?.NetId,
            _ => null
        };
        if (id.HasValue && Names.TryGetValue(id.Value.ToString(), out var name) &&
            AccessTools.Field(node.GetType(), "_nameplateLabel")?.GetValue(node) is MegaLabel label)
            label.SetTextAutoSize(name);
        foreach (var child in node.GetChildren()) RefreshNames(child);
    }
    public static string? Name(ulong id) => Names.GetValueOrDefault(id.ToString());
    public static void AcceptHost(string session) => Session = session;
    private static AdmissionMessage Info() => new()
    {
        Adventure=SaveLibrary.Adventure, Checkpoint=Saved?.Checkpoint??"", EnvironmentHash=Saved?.Environment??"",
        Session = Session, Capabilities = LanCapability.Capabilities, NativeMessages = NativeMessageCompatibility.Capture(), Resume = LanSession.ResumeEntry != null,
        Revision = LanSession.ResumeEntry?.Revision ?? "", Name = LanSession.ResumeEntry?.Name ?? "新的多人冒险",
        Running = RunManager.Instance.IsInProgress,
        RequiresRunState = NeuvilletteRunInterop.Required,
        Count = LanSession.ResumeEntry?.PlayerCount ?? 4, Slots = LanSession.ResumeEntry?.Slots ?? [],
        Act = LanSession.ResumeEntry?.Act ?? 0, Floor = LanSession.ResumeEntry?.Floor ?? 0,
        Occupied = Occupied().Concat(_reservations.ReservedSlots)
            .Append(1UL).Select(id => id.ToString()).Distinct().ToList(), Names = new(Names)
    };
    // Include consumed grants while the native handshake is still in progress.
    private static IEnumerable<ulong> Occupied() => (LanSession.HostedService?.NetHost?.ConnectedPeerIds ?? []).Union(Admitted.Keys);
    private static AdmissionMessage Respond(AdmissionMessage request)
    {
        var info=Info();
        return request.Operation=="info" ? info : Reserve(request,info,Occupied().Append(1UL).ToArray(),People,_reservations,LanSession.Settings.PlayerId);
    }
    internal static AdmissionMessage Reserve(AdmissionMessage request, AdmissionMessage info, ulong[] occupied,
        IReadOnlyDictionary<ulong,ulong> people, SlotReservations reservations,ulong owner)
    {
        if (request.Operation != "reserve") throw new InvalidDataException("未知请求。");
        if (!AdmissionIdentity.Guest(request.Person,owner))
            throw new InvalidOperationException("玩家身份无效或与房主重复。请检查各自的玩家配置，不能共用房主身份。");
        if (info.RequiresRunState && request.Capabilities.RunStateVersion != 1)
            throw new InvalidOperationException("此房间需要局内规则恢复能力1，请所有玩家统一安装同版 LAN Crew 并重启。");
        if (request.Session != info.Session || request.Revision != info.Revision || request.Adventure!=info.Adventure ||
            request.Checkpoint!=info.Checkpoint || request.EnvironmentHash!=info.EnvironmentHash) throw new InvalidOperationException("房间已更换存档，请刷新。");
        _ = new NativeMessageMap(request.NativeMessages, info.NativeMessages);
        if (info.Running) throw new InvalidOperationException("对局已开始，请等待主机保存退出后重新组队。");
        var slot = info.Resume ? request.Slot : request.Person;
        if (info.Resume && !info.Slots.Any(s => s.NativeId == slot && slot != 1))
            throw new InvalidDataException("只能认领现有的客机角色。");
        if (occupied.Contains(slot)) throw new InvalidOperationException("该角色仍在线，不能重复加入或抢占。");
        if (people.Any(p => p.Value == request.Person && occupied.Contains(p.Key)))
            throw new InvalidOperationException("当前玩家身份已在房间内，不能同时认领两个角色。");
        if (!info.Resume && occupied.Length + reservations.ReservedSlots.Count() >= 4 && !reservations.ReservedSlots.Contains(slot))
            throw new InvalidOperationException("房间已满，最多4人。");
        var grant = reservations.Reserve(request.Person, slot, request.Name, occupied, request.Capabilities);
        return info with { Token = grant.Token, Slot = slot, Person=grant.Person };
    }

    public static async Task<AdmissionMessage> Request(SceneTree tree, Endpoint endpoint, AdmissionMessage request,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var connection = new ENetConnection();
        if (connection.CreateHost() != Error.Ok) throw new IOException("无法初始化角色选择连接。");
        ENetPacketPeer? peer = null;
        try
        {
            peer = connection.ConnectToHost(endpoint.Host, endpoint.Port);
            if (peer == null) throw new IOException("无法连接房主。");
            var deadline = Time.GetTicksMsec() + 12000;
            while (Time.GetTicksMsec() < deadline)
            {
                cancellation.ThrowIfCancellationRequested();
                var budget=new ReceiveBudget();budget.Begin(0,Stopwatch.GetTimestamp());
                while (budget.Available(Stopwatch.GetTimestamp()) && connection.TryService(out var data))
                {
                    var message = data!.Value;
                    budget.Count(message.packetData?.Length??0);
                    if (message.type == ENetConnection.EventType.Connect)
                        peer.Send(0, AdmissionWire.Encode(request), 1);
                    if (message.type == ENetConnection.EventType.Disconnect) throw new IOException("房主已断开连接。");
                    if (message.type == ENetConnection.EventType.Receive && message.packetData is {} packet && AdmissionWire.IsControl(packet))
                    {
                        return NetworkDiagnosis.ReadAdmission(packet);
                    }
                }
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            throw new TimeoutException("房间资料请求超时。请统一Mod版本，并检查地址和UDP隧道。");
        }
        finally { peer?.PeerDisconnectNow(); connection.Destroy(); }
    }

    private static void Observe(Task task) => _=task.ContinueWith(static t=>{_ = t.Exception;},
        CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    private static bool Dead(ENetPacketPeer peer) => !GodotObject.IsInstanceValid(peer) ||
        peer.GetState() is ENetPacketPeer.PeerState.Disconnected or ENetPacketPeer.PeerState.Zombie;
    internal static void Register(SlotReservations.Grant grant, ENetPacketPeer? peer=null)
    {
        People[grant.Slot]=grant.Person;
        Admitted[grant.Slot]=new(grant.Person,grant.Name,grant.Capabilities,peer); // Never retain a consumed token.
    }
    internal static void Forget(ENetPacketPeer peer)
    {
        Peers.Remove(peer);
        foreach(var (slot,guest) in Admitted)
            if(ReferenceEquals(guest.Peer,peer)) {
                Admitted.Remove(slot);People.Remove(slot);
                if(Names.Remove(slot.ToString()))_namesPacket=null;
                break;
            }
    }
    internal static void Reconcile(ENetHost host)
    {
        if(!ReferenceEquals(LanSession.HostedService?.NetHost,host))return;
        // Native kicks/handshake failures need not produce another ENet disconnect event.
        foreach(var (slot,guest) in Admitted)
            if(guest.Peer is {} peer && !NativePeerCleanup.Owns(host,slot,peer) && !Handshakes.Any(h=>ReferenceEquals(h.Peer,peer))){
                Forget(peer);NativePeerCleanup.DropHandshake(host,peer);
            }
    }
    private static void Close(ENetHost host, ENetPacketPeer peer)
    {
        NativePeerCleanup.Disconnected(host,peer);
        if(!Dead(peer))peer.PeerDisconnectNow();
    }
    internal static void Warn(Exception ex)
    {
        Rejected++;
        var now=System.Environment.TickCount64;
        if(now<_nextWarning)return;
        _nextWarning=now+5000;
        GD.PushWarning($"[LanCrew] 已拒绝异常连接或报文（{ex.GetType().Name}），本房间累计 {Rejected} 次。");
    }

    public static void Update(ENetHost host)
    {
        if(_updating)return;
        _updating=true;
        try{UpdateCore(host);}finally{_updating=false;}
    }
    private static void UpdateCore(ENetHost host)
    {
        Updates++;
        if (Connection(host) is not ENetConnection connection) return;
        TransportObservation.Bind(host);
        long now=System.Environment.TickCount64;
        for(int i=Handshakes.Count-1;i>=0;i--)
        {
            var (peer,task)=Handshakes[i];
            if(!task.IsCompleted && Peers.Active(peer))continue;
            Handshakes.RemoveAt(i);
            NativePeerCleanup.DropHandshake(host,peer);
            if(task.IsCompletedSuccessfully && Peers.Active(peer) && NativePeerCleanup.Owns(host,Peers.SlotOf(peer),peer))LanCrew.PartyWait.Extend(peer);
            if(!task.IsCompleted)Observe(task);
            else if(!task.IsCompletedSuccessfully){
                if(task.Exception is {} error)Warn(error);Close(host,peer);
                if(!ReferenceEquals(LanSession.HostedService?.NetHost,host))return;
            }
        }
        if(!ReferenceEquals(LanSession.HostedService?.NetHost,host))return;
        if(now>=_nextReconcile){_nextReconcile=now+250;Reconcile(host);}
        Peers.Sweep(now,Dead,peer=>Close(host,peer));
        if(!ReferenceEquals(LanSession.HostedService?.NetHost,host))return;
        // Do not bill reconciliation, handshakes or file uploads to gameplay receive time.
        _budget.Begin(Engine.GetProcessFrames(),Stopwatch.GetTimestamp());
        bool limited=false;
        try {
        // Connect rejection and handshake callbacks can also tear down the room
        // on a `continue` branch. Never poll the departed connection again.
        while (ReferenceEquals(LanSession.HostedService?.NetHost,host) && ReferenceEquals(Connection(host),connection) &&
               _budget.TryHostPoll(Stopwatch.GetTimestamp()) && TransportObservation.Poll(connection,out var result,host))
        {
            var dispatch=TransportObservation.Begin(host);
            try {
            var data = result!.Value;
            _budget.Count(data.type==ENetConnection.EventType.Receive ? data.packetData.Length : 0);
            if (data.type == ENetConnection.EventType.Connect) ConnectEvents++;
            else if (data.type == ENetConnection.EventType.Disconnect) DisconnectEvents++;
            else if (data.type == ENetConnection.EventType.Receive) ReceiveEvents++;
            if (data.type == ENetConnection.EventType.Connect)
            { if(!Peers.Connect(data.peer,now))Close(host,data.peer); continue; }
            if (data.type == ENetConnection.EventType.Disconnect)
            {
                NativePeerCleanup.Disconnected(host,data.peer);
                if (LanSession.HostedService?.NetHost!=host) return;
                continue;
            }
            if (data.type != ENetConnection.EventType.Receive) continue;
            if (data.packetData.Length == 0)
            {
                // 防御空报文；alpha.2实测的进房失败并非空包，不能据此推断Android一定会发送空包。
                if (_emptyPackets < 3) { _emptyPackets++; GD.Print($"[STS2 LAN Co-op] 忽略空报文（{_emptyPackets}/3），已丢弃。"); }
                continue;
            }
            try
            {
                if (ModSyncTransport.IsControl(data.packetData))
                {
                    if (!Peers.Pending(data.peer,now,true)) throw new InvalidDataException("同步只能通过独立连接进行。");
                    ModSyncTransport.Serve(data.peer, data.packetData); continue;
                }
                if (AdmissionWire.IsControl(data.packetData))
                {
                    if(!Peers.Pending(data.peer,now))throw new InvalidDataException("入房资料仅限独立连接。");
                    var request=AdmissionWire.Decode(data.packetData);
                    AdmissionMessage response;
                    try { response = Respond(request); }
                    catch (Exception ex) when(ex is InvalidDataException or InvalidOperationException) { response = new() { Error = ex.Message }; }
                    data.peer.Send(0, AdmissionWire.Encode(response), 1);
                    continue;
                }
                if (data.packetData.Length > 0 && data.packetData[0] == 0)
                {
                    // One handshake per newly connected transport, with a short-lived slot claim.
                    if (!Peers.Pending(data.peer,now))throw new InvalidDataException("握手未登记。");
                    if (data.packetData.Length != 77 || !data.packetData.AsSpan(9, 4).SequenceEqual(AdmissionWire.Magic))
                        throw new InvalidDataException("请所有玩家统一使用支持角色接管的Mod版本。");
                    var id = BinaryPrimitives.ReadUInt64BigEndian(data.packetData.AsSpan(1, 8));
                    if (host.ConnectedPeerIds.Contains(id)) throw new InvalidOperationException("角色仍在线。");
                    if (RunManager.Instance.IsInProgress) throw new InvalidOperationException("对局已开始。");
                    var grant = _reservations.Consume(Encoding.ASCII.GetString(data.packetData, 13, 64), id);
                    Peers.Admit(data.peer,id,now);
                    Register(grant,data.peer);
                    var names = new Dictionary<string, string>(Names) { [id.ToString()] = grant.Name };
                    SetNames(names);
                    data.packetData = data.packetData[..9];
                    Receive(host,data);
                    if(!ReferenceEquals(LanSession.HostedService?.NetHost,host))return;
                    var handshake=Handshake(host,data.peer);
                    if(!ReferenceEquals(LanSession.HostedService?.NetHost,host)){Observe(handshake);return;}
                    Handshakes.Add((data.peer,handshake));
                    _lastBroadcast = 0;
                    continue;
                }
                if(!Peers.Active(data.peer))throw new InvalidDataException("角色尚未完成预留握手。");
                if (data.packetData[0]==(byte)ENetPacketType.Disconnection)
                    Forget(data.peer);
                Receive(host,data);
            }
            catch (Exception ex) { Warn(ex); Close(host,data.peer); }
            if (LanSession.HostedService?.NetHost != host) return;
            } finally { TransportObservation.Dispatched(host,dispatch); }
        }
        } finally {
            // Disconnect callbacks can reset the room while dispatch is on the stack.
            if(ReferenceEquals(LanSession.HostedService?.NetHost,host)){
                long finished=Stopwatch.GetTimestamp();
                limited=!_budget.Available(finished);
                if(limited)BudgetHits++;
                _budget.Pause(finished);
                TransportObservation.Slice(host,limited,_budget.Recovering);
            }
        }
        if (!ReferenceEquals(LanSession.HostedService?.NetHost,host)) return;
        ModSyncTransport.Flush(limited ? 1 : 4);
        if (Time.GetTicksMsec() - _lastBroadcast >= (_namesPacket==null || _hostName!=LanSession.Settings.PlayerName ? 1000UL : 10000UL))
        {
            _lastBroadcast = Time.GetTicksMsec();
            if(_hostName!=LanSession.Settings.PlayerName){Names["1"]=_hostName=LanSession.Settings.PlayerName;_namesPacket=null;}
            if(!host.ConnectedPeerIds.Any())return;
            var bytes = _namesPacket??=AdmissionWire.Encode(new() { Operation = "names", Session=Session, Names = Names });
            // Wrap as an application message so the native client buffers it safely during handshake.
            foreach (var id in host.ConnectedPeerIds.ToArray())
                host.SendMessageToClient(id, bytes, bytes.Length, NetTransferMode.Reliable);
        }
    }
}

[HarmonyPatch(typeof(ENetHost), nameof(ENetHost.Update))]
internal static class AdmissionHostUpdate
{
    private static bool Prefix(ENetHost __instance)
    {
        if (!LanSession.Active || LanSession.HostedService?.NetHost != __instance) return true;
        AdmissionTransport.Update(__instance); return false;
    }
}

[HarmonyPatch(typeof(ENetHost), nameof(ENetHost.StartHost))]
internal static class AdmissionCapacity
{
    private static void Prefix(ref int maxClients) { if (LanSession.Active) maxClients = Math.Max(maxClients, 12); }
}

[HarmonyPatch(typeof(ENetPacket), nameof(ENetPacket.FromHandshakeRequest))]
internal static class AdmissionClientClaim
{
    private static void Postfix(ref ENetPacket __result)
    {
        if (LanSession.Active && AdmissionTransport.ClaimToken is { } token)
            __result = new ENetPacket([.. __result.AllBytes, .. AdmissionWire.Magic, .. Encoding.ASCII.GetBytes(token)]);
    }
}

[HarmonyPatch(typeof(ENetClient), "HandleMessageReceived")]
internal static class AdmissionClientNames
{
    private static bool Prefix(ENetClient __instance,ENetServiceData data)
    {
        if (!LanSession.Active) return true;
        // 空报文无法被原版ENetPacket解析（PacketType取[0]越界），直接丢弃。
        if (data.packetData.Length == 0) return false;
        if (!AdmissionWire.IsNamesEnvelope(data.packetData)) return true;
        if (LanSession.ClientService is NetClientGameService live && !ReferenceEquals(live.NetClient,__instance))return false;
        try
        {
            if(WaitPulse.Matches(data.packetData.AsSpan(1))){
                if(LanSession.ClientService is NetClientGameService client && ReferenceEquals(client.NetClient,__instance) && client.IsConnected)
                    AdmissionTransport.AcceptWait(data.packetData.AsSpan(1),Time.GetTicksMsec());
                return false;
            }
            if(data.packetData.Length>4096)throw new InvalidDataException("昵称表过大。");
            var message=AdmissionWire.Decode(data.packetData.AsSpan(1));
            if(message.Operation=="names" && message.Session==AdmissionTransport.Session){
                AdmissionTransport.SetNames(message.Names);
            }
        }
        catch(Exception ex){ AdmissionTransport.Warn(ex); }
        return false;
    }
}

[HarmonyPatch(typeof(LoadRunLobby), nameof(LoadRunLobby.IsAboutToBeginGame))]
internal static class FixedResumeCount
{
    private static void Postfix(LoadRunLobby __instance, ref bool __result)
    {
        if (LanSession.Active)
            __result &= GameBuild.Connected(__instance).SetEquals(__instance.Run.Players.Select(p => p.NetId));
    }
}

[HarmonyPatch(typeof(NMultiplayerLoadGameScreen), nameof(NMultiplayerLoadGameScreen.ShouldAllowRunToBegin))]
internal static class FixedResumeConfirmation
{
    private static bool Prefix(NMultiplayerLoadGameScreen __instance, ref Task<bool> __result)
    {
        if (!LanSession.Active) return true;
        var lobby = (LoadRunLobby)AccessTools.Field(typeof(NMultiplayerLoadGameScreen), "_runLobby").GetValue(__instance)!;
        __result = AdmissionTransport.ConfirmResume(lobby);
        return false;
    }
}

[HarmonyPatch(typeof(NMultiplayerLoadGameScreen), nameof(NMultiplayerLoadGameScreen._Process))]
internal static class ResumeWaitingText
{
    private static void Postfix(NMultiplayerLoadGameScreen __instance)
    {
        if (!LanSession.Active) return;
        if (AccessTools.Field(typeof(NMultiplayerLoadGameScreen), "_runLobby").GetValue(__instance) is not LoadRunLobby lobby) return;
        var label = __instance.GetNodeOrNull<Label>("LanResumeCount");
        if (label == null)
        {
            label = new Label { Name = "LanResumeCount", MouseFilter = Control.MouseFilterEnum.Ignore };
            label.AddThemeFontSizeOverride("font_size",22);__instance.AddChild(label);
            label.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopWide);
            label.OffsetLeft=26;label.OffsetRight=-284;label.OffsetTop=30;label.OffsetBottom=112;
            label.AutowrapMode=TextServer.AutowrapMode.WordSmart;label.MaxLinesVisible=2;
            label.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
        }
        label.Text = AdmissionTransport.Saved?.CheckFailed==true ? "保存点或模组未能复核，请核对存档与模组后重新准备。" :
            $"续局 · {GameBuild.Connected(lobby).Count}/{lobby.Run.Players.Count} 人 · 等待全员就绪";
    }
}
