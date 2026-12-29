// Explicit boundaries: no sockets, game process, real storage paths, engine or
// Steam/FRP calls. Real page/skin/options/menu/preview implementations are linked.
using System.Reflection;
using Godot;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace HarmonyLib
{
    [AttributeUsage(AttributeTargets.Class)]public class HarmonyPatch:Attribute { public HarmonyPatch(Type type,string method){} }
    public static class AccessTools
    {
        const BindingFlags Flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
        public static FieldInfo Field(Type type,string name)=>type.GetField(name,Flags)!;
        public static MethodInfo Method(Type type,string name)=>type.GetMethod(name,Flags)!;
    }
}
namespace MegaCrit.Sts2.Core.Nodes.GodotExtensions {public class NButton:Button{public bool IsEnabled=>!Disabled;public void Enable()=>Disabled=false;}}
namespace MegaCrit.Sts2.Core.Nodes.Screens.MainMenu
{
    public class NMultiplayerSubmenu:Control{}
    public class NSingleplayerSubmenu:Control{public void _Ready(){}}
    public class NMainMenu:Control{public NSubmenuStack SubmenuStack {get;}=new();public void RefreshButtons(){}}
    public class NSubmenuStack:GodotObject
    {
        public bool SubmenusOpen=>top!=null;
        public event Action? StackModified;
        public NMultiplayerSubmenu? Multiplayer;private Control? top;
        public T GetSubmenuType<T>() where T:Control=>(T)(Control)Multiplayer!;
        public void Push(Control menu){top=menu;StackModified?.Invoke();}
        public void Pop(){top=null;StackModified?.Invoke();}
        public Control? Peek()=>top;
    }
}
namespace MegaCrit.Sts2.Core.Platform.Steam{public static class SteamInitializer{public static bool Initialized=true;}}
namespace MegaCrit.Sts2.Core.Runs{public enum GameMode{Standard} public class RunManager{public static RunManager Instance{get;}=new();public bool IsInProgress{get;set;}}}
namespace MegaCrit.Sts2.Core.Nodes{public class NGame:Node{public static NGame? Instance{get;set;}public NMainMenu? MainMenu;public SceneTransition Transition{get;}=new();}public class SceneTransition{public bool InTransition;}}
namespace MegaCrit.Sts2.Core.Nodes.CommonUi{public class NModalContainer{public static NModalContainer? Instance;public Control? OpenModal;}}
namespace MegaCrit.Sts2.Core.Entities.Multiplayer
{
    // Native-shaped value type for the source-linked UI boundary. Real NetErrorInfo is tested in the net suite.
    public enum NetError {None,Quit,QuitGameOver,HostAbandoned,Kicked,InvalidJoin,CancelledJoin,LobbyFull,RunInProgress,NotInSaveGame,VersionMismatch,JoinBlockedByUser,StateDivergence,HandshakeTimeout,ModMismatch,InvalidHandshake,LobbyJoinTimeout,DreadNotUnlocked,BlitzNotUnlocked,NoInternet,Timeout,InternalError,UnknownNetworkError,RateLimited,TryAgainLater,FailedToHost,SecureConnectionFailed}
    public struct NetErrorInfo(NetError reason,bool selfInitiated)
    {
        private string _debugReason="";
        public bool SelfInitiated=>selfInitiated;
        public NetError GetReason()=>reason;
        public override string ToString()=>_debugReason;
    }
}
namespace MegaCrit.Sts2.Core.Multiplayer.Game{public class Unused{}}
namespace MegaCrit.Sts2.Core.Multiplayer
{
    public class NetHostGameService
    {
        public event Action<MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo>? Disconnected;
        internal void Drop()=>Disconnected?.Invoke(default);
    }
}
namespace MegaCrit.Sts2.Core.Multiplayer.Connection{public class ClientConnectionFailedException(MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo value):Exception("native failure: "+value){public MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo info=value;}}
namespace MegaCrit.Sts2.Core.Multiplayer.Transport.ENet{public enum ENetPacketType{ApplicationMessage}}
namespace Sts2LanCoop.Core
{
#if HISTORICAL_MENU
    // Only the immutable pre-menu baseline sources reference these removed APIs.
    public sealed partial record AdmissionMessage { public string PreviousRoom=>""; }
#endif
    public record SlotSummary{
        public ulong NativeId{get;init;} public string Character{get;init;}="IRONCLAD";public string CharacterTitle{get;init;}="";
        public int Hp{get;init;} public int MaxHp{get;init;} public int Gold{get;init;}
        public List<string> Relics{get;init;}=[];public List<string> Deck{get;init;}=[];public Dictionary<string,string> Titles{get;init;}=[];
    }
    public record RunEntry
    {
        public string Id{get;init;}="";public string Name{get;init;}="";public int Act{get;init;}public int Floor{get;init;}
        public int PlayerCount{get;init;}public DateTimeOffset SavedAt{get;init;}
    }
    public class RunCatalog{public string RootPath=>Path.GetFullPath("catalog");}
}
namespace Sts2LanCoop.Mod
{
    static class LanSession
    {
        internal static LanSettings Settings{get;set;}=new(){PlayerId=8001};
        internal static bool Active{get;set;}
        internal static int Saves,Hosts,Joins,HostChecks,JoinChecks;
        internal static string? HostBlock=null,JoinBlock=null;
        internal static MegaCrit.Sts2.Core.Multiplayer.NetHostGameService? HostedService=null;
        internal static AdmissionMessage? JoinedRoom;internal static Endpoint? JoinedEndpoint;internal static ulong? JoinedSlot;
        internal static Func<Node,CancellationToken,Task>? HostHandler=null;
        internal static Func<CancellationToken,Task>? JoinHandler=null;
        internal static void Save(){Saves++;new SettingsStore("settings.json").Save(Settings);}
        internal static string? GetHostBlockReason(){HostChecks++;return HostBlock;}
        internal static string? GetJoinBlockReason(){JoinChecks++;return JoinBlock;}
        internal static Task Host(NMultiplayerSubmenu menu,string? name=null,RunEntry? resume=null)=>Open(menu,name,resume);
        internal static async Task Open(NMultiplayerSubmenu menu,string? name,RunEntry? resume,CancellationToken stop=default)
        {Hosts++;if(HostHandler!=null)await HostHandler(menu,stop);}
        internal static async Task Join(NMultiplayerSubmenu menu,Endpoint ep,Action<CancellationTokenSource> callback,ulong? slot,AdmissionMessage? room,JoinProfile? profile=null)
        {
            Joins++;JoinedSlot=slot;JoinedRoom=room;JoinedEndpoint=ep;using var stop=new CancellationTokenSource();callback(stop);if(JoinHandler!=null)await JoinHandler(stop.Token);
        }
    }
    static class LanCapability
    {
        internal static string Platform="Windows";
        internal static bool Windows=>Platform=="Windows";internal static bool Linux=>Platform=="Linux";internal static bool Android=>Platform=="Android";
        internal static bool CanInspectMods=>true;internal static string? HostBlockReason=>null;internal static string? ModSyncBlockReason=>Windows?null:"blocked";internal static string? SharedUnlockBlockReason=>Windows?null:"blocked";
    }
    static class AdmissionTransport
    {
#if REAL_SYNC
        internal static string Session=>"fixture-room";
        internal static void Warn(Exception ex)=>throw new Exception("Unexpected server-side work",ex);
#endif
        internal static int Requests;internal static Func<CancellationToken,Task<AdmissionMessage>>? Handler;
        internal static Func<AdmissionMessage,byte[]>? WireReply=null;
        internal static Task<AdmissionMessage> Request(SceneTree tree,Endpoint ep,AdmissionMessage request,CancellationToken token)
        {
            Requests++;
            // Socket boundary only: marked wire replies use the exact production response decoder/classifier.
            if(WireReply!=null)return Task.FromResult(NetworkDiagnosis.ReadAdmission(WireReply(request)));
            return Handler?.Invoke(token)??Task.FromResult(new AdmissionMessage{Session="new-room",Name="fixture",NativeMessages=["A"]});
        }
    }
#if !REAL_SYNC
    static class ModSyncWorkflow
    {
        internal static int Checks,PendingCalls;internal static Action<string>? PendingAddress,PendingStatus;
        internal static Func<CancellationToken,Task<bool>>? Handler=null;internal static string? ProfileRoom;
        public static async Task<bool> Check(Node parent,Endpoint ep,Action<string> progress,CancellationToken token,Action<SyncProfile>? checkRoom=null)
        {
            Checks++;
            // Marked preflight responses must fail BEFORE room acceptance, admission or the session boundary.
            var profile=ModSyncTransport.WireReply!=null
                ? await ModSyncTransport.ReadProfile(parent.GetTree(),ep,token)
                : new SyncProfile{Session=ProfileRoom??"new-room"};
            token.ThrowIfCancellationRequested();checkRoom?.Invoke(profile);
            return Handler!=null?await Handler(token):true;
        }
        public static void ShowPending(Node parent,Action<string> address,Action<string> status){PendingCalls++;PendingAddress=address;PendingStatus=status;}
        public static Task RestoreLatest(Node parent,CancellationToken token)=>Task.CompletedTask;
    }
    static class MobileModSync
    {public static Task<bool> Check(Node parent,Endpoint ep,Action<string> progress,CancellationToken token,bool offerDownload,Action<SyncProfile>? checkRoom=null)=>ModSyncWorkflow.Check(parent,ep,progress,token,checkRoom);}
#endif
    static class WorkshopOrganizationWorkflow
    {internal static int LastCalls;public static void ShowLastResult(Action<string> status)=>LastCalls++;public static Task Organize(Node parent,Action<string> status,CancellationToken stop,bool restore)=>Task.CompletedTask;}
    static class SharedUnlocks{public static void Configure(Node parent,Action<string> status){}}
#if !REAL_PICKER
    static class SavedRolePicker
    {
        internal record Choice(AdmissionMessage Room,ulong Slot);
        internal static Func<CancellationToken,Task<Choice?>>? Handler;
        public static Task<Choice?> Choose(Node parent,Endpoint ep,AdmissionMessage room,CancellationToken stop)=>Handler?.Invoke(stop)??Task.FromResult<Choice?>(new(room,8001));
    }
#endif
    static class GameBuild{public static string Version=>"v0.115.0";public static bool Supported=>true;}
    static class HostDiagnostics{public static string Tunnel()=>"公网可达性需实际连接验证";}
    static class ModSyncInventory
    {
        internal static int Captures;public static void CaptureStartup()=>Captures++;
        public static string LastEnvironment=>new('A',64);public static string EnvironmentHash(IEnumerable<SyncMod> mods)=>LastEnvironment;
        internal static Func<Task>? ReadyHandler=null;
        internal static readonly PreviewCache Saves=new();public static Task EnsureReady()=>ReadyHandler?.Invoke()??Task.CompletedTask;
        public static Task EnsureFresh()=>EnsureReady();
#if REAL_SYNC
        internal static List<SyncMod> LocalMods=[];internal static int Scans;internal static SyncProfile? ScannedHost;
        public static Task<List<SyncMod>> Read(SyncProfile? host=null){Scans++;ScannedHost=host;return Task.FromResult(LocalMods);}
        public static Task<SyncProfile> HostProfile()=>throw new Exception("Unexpected host inventory");
        public static string Storage=>Path.GetFullPath("sts2_lan_coop/modsync");
        public static string Cache=>Path.Combine(Storage,"cache");public static string MobileImports=>Path.Combine(Storage,"import");
        public static string GameRoot=>throw new Exception("Game installation access forbidden in fixture");
#endif
    }
    class PreviewCache
    {
        public long? PreviewScan=>1;
        public List<SyncMod> Preview(out long? scan){scan=1;return [new(){Id="LanCrew",Version=LanCrew.Plugin.Version,Fingerprint="fixture",Loaded=true}];}
    }
    static class NativeMessageCompatibility{public static List<string> Capture()=>["A"];}
#if !REAL_SYNC
    static partial class ModSyncTransport
    {
        internal static int Reads;internal static Func<Task<SyncProfile>>? ReadHandler=null;
        internal static Func<SyncMessage,byte[]>? WireReply=null;
        public static Task<SyncProfile> ReadProfile(SceneTree tree,Endpoint ep,CancellationToken stop)
        {
            Reads++;stop.ThrowIfCancellationRequested();
            if(WireReply!=null){
                // No socket/file acquisition: exact source-linked production decoder and CheckResponse.
                var request=new SyncMessage{RequestId=1,Operation="info"};
                Client.CheckResponse(Client.ReadResponse(WireReply(request)),request);
            }
            return ReadHandler?.Invoke()??Task.FromResult(new SyncProfile{Session="preview",Game=GameBuild.Version,Mods=ModSyncInventory.Saves.Preview(out _)});
        }
    }
#endif
    static class RunStorage{public static string Scope="fixture";internal static int Recovers;public static void RecoverMultiplayerSlot()=>Recovers++;public static void RequireIdle(){}}
#if HISTORICAL_MENU
    static class ClientRecovery{public static bool Opening=>false;}
#endif
    static class SaveBrowser{public static void Open(Node node,bool solo){}}
    class SoloSlot{public byte[]? Selected=>null;public static SoloSlot Read(string path)=>new();}
    static class SoloLibrary{public static string WorkingPath=>"solo";public static RunEntry? Resolve(SoloSlot slot)=>null;public static void ContinueNative(SoloSlot slot){}public static RunCatalog Catalog=>new();}
    static class SaveLibrary{public static RunData Decode(byte[] bytes)=>new();}
    class RunData{public MegaCrit.Sts2.Core.Runs.GameMode GameMode=>MegaCrit.Sts2.Core.Runs.GameMode.Standard;}
}
namespace LanCrew
{
    public static partial class Plugin
    {
        public const string Version="0.8.18";
        static bool Active=>LanSession.Active;static bool dialog=false;static long session=0;
        static LanSettings Settings=>LanSession.Settings;static RunCatalog Catalog=>new();
        static void Guard(Action action)=>action();
        static object? Call(string type,string method,params object?[] args)=>HarmonyLib.AccessTools.Method(typeof(Plugin).Assembly.GetType("Sts2LanCoop.Mod."+type)!,method).Invoke(null,args);
        static T Prop<T>(string type,string property)=>(T)typeof(Plugin).Assembly.GetType("Sts2LanCoop.Mod."+type)!.GetProperty(property,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
#if REAL_SYNC
        internal static byte[] ReadSyncJson(string path)=>throw new Exception("Unexpected existing transaction read");
#endif
        internal static Exception? PanelError(Exception error,Action<string> status)=>error;
        internal static void Toast(Node parent,string text){}
        static string Preflight()=>"本机 v0.115.0 · LAN Crew 0.8.18";
        internal static void TrackPage(Control page){}
        internal static bool EndingNotice(Node parent,string title,ref string text)=>true;
        static Task Interrupted(Node parent)=>Task.CompletedTask;
        static void RequireCurrent(RunCatalog c,RunEntry e){}
        static bool Archived(RunCatalog c,RunEntry e)=>false;
        static string? HistoryDirectory(RunCatalog c)=>null;
        static IEnumerable<RunEntry> Candidates(RunCatalog c,ulong owner,string? dir)=>[];
        internal static IEnumerable<RunEntry> InspectCatalog(RunCatalog c)=>[];
        static Task<T> ScanAsync<T>(Func<T> action,CancellationToken stop)=>Task.FromResult(action());
        static void History(Node parent,Func<RunEntry,Task> launch){}
    }
}
