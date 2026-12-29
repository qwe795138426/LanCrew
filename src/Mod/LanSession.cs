using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

internal static class LanSession
{
    public static bool Active { get; private set; }
    public static ulong LocalId { get; private set; }
    internal static INetClientGameService? ClientService {get;private set;}
    public static NetHostGameService? HostedService { get; private set; }
    public static RunEntry? ResumeEntry { get; private set; }
    private static int _generation;
    private static SettingsStore? _store;
    private static LanSettings? _settings;
    public static LanSettings Settings => _settings ??= Store.Load();
    private static SettingsStore Store => _store ??= new SettingsStore(
        ProjectSettings.GlobalizePath("user://sts2_lan_coop/settings.json"));

    public static void Save() => Store.Save(Settings);
    // Reading a shortcut must never initialize a LAN identity on disk.
    internal static (string Reload,string Same,string Random) SoloKeys {
        get {
            var s=_settings ?? (File.Exists(ProjectSettings.GlobalizePath("user://sts2_lan_coop/settings.json")) ? Store.Load() : null);
            return s==null?("Ctrl+F8","off","off"):(s.QuickReloadHotkey,s.SameRestartHotkey,s.RandomRestartHotkey);
        }
    }

    // 与平台无关的公共检查：游戏版本、外部QuickSL和重复的LAN Mod。
    public static string? GetBlockReason()
    {
        if (LanCrew.Plugin.Conflict() is { } legacy) return legacy;
        var version = MegaCrit.Sts2.Core.Debug.ReleaseInfoManager.Instance.ReleaseInfo?.Version;
        if (!GameBuild.Supported)
            return $"当前游戏版本 {version ?? "未知"}，此DLL支持 {SupportedGameVersions.Display}。";
        var quick = AppDomain.CurrentDomain.GetAssemblies().Select(a=>a.GetName().Name).FirstOrDefault(name=>
            string.Equals(name,"QuickSL",StringComparison.OrdinalIgnoreCase) || string.Equals(name,"QuickSlAndRerollStart",StringComparison.OrdinalIgnoreCase));
        if (quick!=null)
            return $"本机已加载 {quick}，LAN Crew 已内置全员快速 SL。请禁用外部快速 SL 并重启，避免两套重载同时执行。";
        var conflict = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
        {
            var name = a.GetName().Name ?? "";
            return name.Contains("sts2_lan_connect", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("LAN.Multiplayer", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("LanSpire", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("DirectConnectIP", StringComparison.OrdinalIgnoreCase);
        });
        return conflict == null ? null : $"检测到其他 LAN Mod：{conflict.GetName().Name}。请在独立测试配置中仅启用一个 LAN Mod，并重启游戏。";
    }

    // 期1起按能力判定：Android只放宽客机加入，主机等其他入口各自返回原因。
    public static string? GetJoinBlockReason() => LanCapability.JoinBlockReason ?? GetBlockReason();
    public static string? GetHostBlockReason() => LanCapability.HostBlockReason ?? GetBlockReason();

    private static NSubmenuStack Stack(NMultiplayerSubmenu menu) =>
        (NSubmenuStack)(AccessTools.Field(typeof(NSubmenu), "_stack")?.GetValue(menu)
            ?? throw new MissingFieldException("NSubmenu._stack"));

    private static void Begin(ulong id)
    {
        if (Active) throw new InvalidOperationException("已有 LAN 会话，请先离开房间。");
        var block = GetBlockReason();
        if (block != null) throw new InvalidOperationException(block);
        RitsuNetworkInterop.Ensure();
        NeuvilletteRunInterop.Ensure();
        Settings.Validate();
        Save();
        ClientReturn.NewSession(keepSeat:id!=1);
        LocalId = id;
        Active = true;
        RunStateTrust.Reset();
        RunEndFlow.Reset();
        _generation++;
        AdmissionTransport.Reset();
        QuickReload.Reset();
        LanCrew.Plugin.Begin();
    }

    public static Task<NetHostGameService> Host(NMultiplayerSubmenu menu, string? name = null, RunEntry? resume = null)
        => Open(menu,name,resume);

    internal static async Task<NetHostGameService> Open(NMultiplayerSubmenu menu, string? name, RunEntry? resume, RestartPreferences? restart=null, CancellationToken stop=default, string? nextRoom=null)
    {
        if (GetHostBlockReason() is { } blocked) throw new InvalidOperationException(blocked);
        // 手机建房或续局前先确认存档目录可写，避免开局后才发现无法归档。
        LanMobileLifecycle.ProbeSaveAccess();
        byte[]? bytes = null;
        if (resume == null) await SaveLibrary.New(menu,restart?.Name??name,stop); else bytes = await SaveLibrary.Select(menu,resume,stop);
        SerializableRun? run;
        try
        {
            stop.ThrowIfCancellationRequested(); // If a slot was already acquired, AbortOpening returns it.
            restart?.RequireSettings(Settings);
            if (bytes != null) NeuvilletteRunInterop.ValidateSave(bytes);
            run = bytes == null ? null : RunManager.CanonicalizeSave(SaveLibrary.Decode(bytes, attachExtensions: true), 1);
            Begin(1); // ENetHost.NetId is natively fixed to 1.
        }
        catch { await AbortOpening(); throw; }
        ResumeEntry = resume;
        var generation = _generation;
        NetHostGameService? host=null;
        try
        {
            stop.ThrowIfCancellationRequested();
            if(nextRoom!=null)AdmissionTransport.AcceptHost(nextRoom); // Public destination from the confirmed departure notice.
            if(run!=null)AdmissionTransport.Saved=new SavedLobby(AdmissionTransport.Session,resume!,run,ModSyncInventory.LastEnvironment,RunStorage.Scope);
            host=GameBuild.Host();
            var error = host.StartENetHost(Settings.HostPort, LanSettings.MaximumPlayers);
            if (error.HasValue) throw new InvalidOperationException($"建房失败：{error.Value}。请检查 UDP 端口是否被占用。");
            BindHost(host,generation);
            LanMobileLifecycle.HostingStarted();
            ModSyncTransport.Warm();
            string? fallback=null;
            if (run == null)
            {
                var screen = Stack(menu).GetSubmenuType<NCharacterSelectScreen>();
                screen.InitializeMultiplayerAsHost(host, LanSettings.MaximumPlayers);
                if(restart?.Seed is {} seed)RestartPreferences.InitializeSeed(screen.Lobby,seed);
                Stack(menu).Push(screen); // native OnSubmenuOpened initializes buttons/defaults first
                if(restart!=null){
                    fallback=restart.Restore(screen,host);
                    if(restart.Seed!=null)LanCrew.Plugin.CheckSeed(restart.Seed,screen.Lobby.Seed);
                }
                InvitePanel.Show(screen, host, Settings);
                OwnerTransportLoop.AddToggle(screen,host);
            }
            else
            {
                var screen = Stack(menu).GetSubmenuType<NMultiplayerLoadGameScreen>();
                screen.InitializeAsHost(host, run);
                Stack(menu).Push(screen);
                InvitePanel.Show(screen, host, Settings);
                OwnerTransportLoop.AddToggle(screen,host);
            }
            LanCrew.Plugin.Watch(host);
            if(!string.IsNullOrEmpty(fallback))NativeUi.Notice(menu,"重开设置需确认",fallback);
            else if(restart?.Seed is {} selected)LanCrew.Plugin.HudToast("同种重开 · "+selected);
            return host;
        }
        catch
        {
            AbortHost(host,generation);
            throw;
        }
    }

    internal static void AbortHost(INetHostGameService? host,int generation)
    {
        try { host?.Disconnect(NetError.InternalError, now: true); }
        finally { if (generation==_generation) End(); }
    }

    public static async Task Join(NMultiplayerSubmenu menu, Endpoint endpoint, Action<CancellationTokenSource> onCancellation,
        ulong? selectedSlot = null, AdmissionMessage? inspected = null, JoinProfile? profile=null)
    {
        if (QuickReload.Busy) throw new InvalidOperationException("请等待本次SL及恢复结束后再入房。");
        if (GetJoinBlockReason() is { } blocked) throw new InvalidOperationException(blocked);
        using var cancellation = new CancellationTokenSource();
        onCancellation(cancellation);
        await WorkingSlotAccess.Acquire(menu, stop: cancellation.Token);
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            Begin(Settings.PlayerId);
        }
        catch { await AbortOpening(); throw; }
        var generation = _generation;
        cancellation.CancelAfter(TimeSpan.FromSeconds(20));
        JoinFlow? flow = null;
        var transferred = false;
        try
        {
            var info = inspected ?? await AdmissionTransport.Request(menu.GetTree(), endpoint, new(), cancellation.Token);
            if ((info.RequiresRunState || NeuvilletteRunInterop.Required) && info.Capabilities.RunStateVersion != 1)
                throw new InvalidOperationException("房主版本不能完整恢复本局规则，请统一安装同版 LAN Crew 并重启。");
            if (info.Resume && !selectedSlot.HasValue)
                throw new InvalidOperationException("请先查看房间并选择一个已有的客机角色。");
            if(info.Running || !Guid.TryParseExact(info.Adventure,"N",out _) || !Guid.TryParseExact(info.Session,"N",out _))
                throw new InvalidOperationException("房间已变化，请重新查看房间。");
            if(info.Resume){
                SavedRoleChoice.Validate(info);
                if(!SavedRoleChoice.CanSelect(info,selectedSlot!.Value))throw new InvalidOperationException("该角色已不可选，请刷新。");
            }
            if(profile==null)throw new InvalidOperationException("请先检查房间与模组后手动加入。");
            profile.Require(info,ModSyncInventory.LastEnvironment);
            var scope=RunStorage.Scope;
            var request = new AdmissionMessage
            {
                Operation = "reserve", Session = info.Session, Revision = info.Revision, Adventure=info.Adventure,
                EnvironmentHash=info.EnvironmentHash, Checkpoint=info.Checkpoint,
                NativeMessages = NativeMessageCompatibility.Capture(),
                Capabilities = LanCapability.Capabilities,
                Person = Settings.PlayerId, Name = Settings.PlayerName, Slot = selectedSlot ?? Settings.PlayerId
            };
            var grant=await AdmissionTransport.Request(menu.GetTree(),endpoint,request,cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!Active || _generation!=generation || request.Person!=Settings.PlayerId || scope!=RunStorage.Scope || !GodotObject.IsInstanceValid(menu) ||
                !menu.IsVisibleInTree() || menu.IsQueuedForDeletion()) throw new OperationCanceledException("入房页面、会话或身份已变化。");
            ValidateGrant(info, grant, selectedSlot ?? Settings.PlayerId,request.Person);
            profile.Require(grant,ModSyncInventory.LastEnvironment);
            LocalId = grant.Slot;
            AdmissionTransport.AcceptHost(info.Session);
            NativeMessageCompatibility.AcceptHost(grant.NativeMessages);
            AdmissionTransport.ClaimToken = grant.Token;
            AdmissionTransport.SetNames(grant.Names);
            AdmissionTransport.Names[LocalId.ToString()] = Settings.PlayerName;
            cancellation.Token.ThrowIfCancellationRequested();
            var initializer = new ENetClientConnectionInitializer(LocalId, endpoint.Host, endpoint.Port);
            flow = GameBuild.Join(initializer);
            using var cancelNativeJoin = cancellation.Token.Register(flow.CancelToken.Cancel);
            var result = await GameBuild.BeginJoin(flow, initializer, menu.GetTree());
            cancellation.Token.ThrowIfCancellationRequested();
            if (!Active || _generation!=generation || AdmissionTransport.Session!=grant.Session || request.Person!=Settings.PlayerId)
                throw new OperationCanceledException("入房会话或身份已变化。");
            AdmissionTransport.ClaimToken=null; // Native handshake has completed.
            if(scope!=RunStorage.Scope || !GodotObject.IsInstanceValid(menu) || !menu.IsVisibleInTree() || menu.IsQueuedForDeletion())throw new OperationCanceledException("入房页面已变化。");
            profile.Require(grant,ModSyncInventory.LastEnvironment);
            if (result.gameMode != GameMode.Standard) throw new InvalidOperationException("仅支持普通合作对局。");
            if (result.sessionState == RunSessionState.InLobby && result.joinResponse.HasValue && !info.Resume)
            {
                var screen = Stack(menu).GetSubmenuType<NCharacterSelectScreen>();
                screen.InitializeMultiplayerAsClient(GameBuild.Service(flow)!, result.joinResponse.Value);
                Stack(menu).Push(screen);
            }
            else if (result.sessionState == RunSessionState.InLoadedLobby && result.loadJoinResponse.HasValue && info.Resume)
            {
                SavedLobby.CheckReceived(grant,result.loadJoinResponse.Value.serializableRun,profile,ModSyncInventory.LastEnvironment);
                var screen = Stack(menu).GetSubmenuType<NMultiplayerLoadGameScreen>();
                screen.InitializeAsClient(GameBuild.Service(flow)!, result.loadJoinResponse.Value);
                Stack(menu).Push(screen);
            }
            else throw new InvalidOperationException("房间状态已变化，请刷新后重新加入。");
            BindClient(GameBuild.Service(flow)!,generation,new JoinedSeat(endpoint,grant.Adventure,grant.Session,grant.Slot,request.Person,scope));
            transferred = true;
            var hostName=grant.Names.GetValueOrDefault("1");
            Settings.RememberSuccessfulConnection(endpoint,RecentFriend.Displayable(hostName)?hostName:"房主");
            try { Save(); }
            catch (IOException ex) { GD.PushWarning($"[STS2 LAN Co-op] 已入房，但连接历史保存失败：{ex.Message}"); }
            catch (UnauthorizedAccessException ex) { GD.PushWarning($"[STS2 LAN Co-op] 已入房，但连接历史保存失败：{ex.Message}"); }
        }
        finally
        {
            if (!transferred)
            {
                try
                {
                    if (flow != null) GameBuild.Service(flow).Disconnect(NetError.CancelledJoin, now: true);
                }
                finally { if (generation==_generation) End(); }
            }
            flow?.CancelToken.Dispose();
        }
    }

    internal static void BindClient(INetClientGameService client,int generation,JoinedSeat seat)
    {
        ClientService=client;ClientReturn.Remember(seat);
        OwnerTransportLoop.Start();
        void Disconnected(NetErrorInfo error)
        {
            client.Disconnected-=Disconnected;
            if (_generation!=generation || !Active || !ReferenceEquals(ClientService,client)) return;
            ReturnAddress? offer=null;
            try {
                offer=RoomDeparture.OnDisconnect(seat,error);
                NetworkDiagnosis.Advisory(()=>{
                    var diagnosis=offer?.Reason is Departure.Rebuild or Departure.Restart?offer.Message:NetworkDiagnosis.Describe(error,LanCrew.Plugin.NetworkSnapshot(1));
                    if(offer?.Reason==Departure.Interrupted)offer=offer with{Diagnostic=diagnosis};
                    Console.WriteLine("[LanCrew Net] "+diagnosis);
                });
            }
            finally { End(); }
            if(offer!=null)ClientReturn.Offer(offer,()=>_generation==generation && !Active);
        }
        client.Disconnected+=Disconnected;
        if(client is NetClientGameService live)NetworkDiagnosis.Advisory(()=>LanCrew.PartyWait.Client(live));
    }

    internal static void ValidateGrant(AdmissionMessage info, AdmissionMessage grant, ulong expected, ulong person)
    {
        if (!Guid.TryParseExact(info.Session,"N",out _) || grant.Session!=info.Session || grant.Revision!=info.Revision ||
            !Guid.TryParseExact(info.Adventure,"N",out _) || grant.Adventure!=info.Adventure || grant.Person!=person || person<=3000 ||
            grant.Capabilities!=info.Capabilities || !grant.NativeMessages.SequenceEqual(info.NativeMessages) || grant.RequiresRunState!=info.RequiresRunState ||
            grant.Resume!=info.Resume || info.Running || grant.Running || grant.Slot!=expected || expected<=1 || !AdmissionWire.Hash(grant.Token) ||
            info.Resume && (!SavedRoleChoice.SameAdventure(info,grant) || !AdmissionWire.Hash(grant.Checkpoint) || !AdmissionWire.Hash(grant.EnvironmentHash)))
            throw new InvalidDataException("房间、角色或预留令牌不匹配，请重新查看房间。");
    }

    private static async Task AbortOpening()
    {
        if (Active) End();
        else await RunStorage.ReleaseLanSlot();
    }

    internal static void BindHost(NetHostGameService host,int generation)
    {
        HostedService = host;
        EndingDeletion.Remember(host);
        host.Disconnected += _ => { if (_generation == generation && ReferenceEquals(HostedService,host)) End(); };
        OwnerTransportLoop.Start();
    }

    // A recovery ticket may cross this one host teardown, not a later room reset.
    internal static (string? From,string? To) LastHostExit { get; private set; }
    private static void End()
    {
        if(!Active)return;
        OwnerTransportLoop.Stop();
        LanMobileLifecycle.HostingEnded();
        if (HostedService is {} host) RunStorage.BeginReturn(host);
        SaveLibrary.Ahead.Clear();
        var departingRoom = HostedService != null && LocalId == 1 ? AdmissionTransport.Session : null;
        Active = false;
        LocalId = 0;
        HostedService = null;
        ClientService = null;
        ResumeEntry = null;
        AdmissionTransport.Reset();
        LastHostExit = (departingRoom, AdmissionTransport.Session);
        LanCrew.Plugin.End();
        _ = RunStorage.ReleaseLanSlot();
    }
}
