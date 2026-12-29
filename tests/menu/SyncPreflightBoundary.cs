// Only socket/engine/local-inventory/platform boundaries. Production Profile, Request,
// Download, both Check workflows, dialogs, mobile report writer and LanPanel are linked.
using System.Text.Json.Serialization.Metadata;
using Sts2LanCoop.Core;
using Godot;
namespace Godot
{
    public record struct Vector2I(int X,int Y);
    public class RichTextLabel:Control{public string Text{get;set;}="";public TextServer.AutowrapMode AutowrapMode;public bool BbcodeEnabled,SelectionEnabled,ScrollActive;}
    public class ConfirmationDialog:Control
    {
        public string Title{get;set;}="";public Vector2I MinSize{get;set;}
        public event Action? Confirmed,Canceled;
        readonly Button ok=new(),cancel=new();
        public Button GetOkButton()=>ok;public Button GetCancelButton()=>cancel;
        internal static bool Approve=true;internal static readonly List<string> Titles=[];
        internal Vector2I Requested;
        internal readonly List<(Button Button,string Action)> Extras=[];
        public Button AddButton(string text,bool right,string action){var b=new Button{Text=text};Extras.Add((b,action));return b;}
        public void PopupCentered(Vector2I size){Requested=size;Titles.Add(Title);if(Approve)Confirmed?.Invoke();else Canceled?.Invoke();}
    }
    public class SceneTreeTimer{public static class SignalName{public const string Timeout="timeout";}}
    public static class Time{public static ulong GetTicksMsec()=>Engine.Frame*16;}
    public class ENetPacketPeer(ENetConnection connection):GodotObject
    {
        public enum PeerState{Connected}
        public PeerState GetState()=>PeerState.Connected;
        public void Send(int channel,byte[] packet,int flags)=>connection.Send(packet);
        public void PeerDisconnectNow()=>ENetConnection.Disconnects++;
    }
    public class ENetConnection:GodotObject,IDisposable
    {
        public enum EventType{Connect,Disconnect,Receive}
        readonly Queue<(EventType type,byte[] packetData)> events=[];
        internal static Func<SyncMessage,byte[]>? Reply;
        internal static int Created,Destroyed,Disposed,Disconnects;
        internal static readonly List<SyncMessage> Requests=[];
        public Error CreateHost(){Created++;return Error.Ok;}
        public ENetPacketPeer ConnectToHost(string host,int port){events.Enqueue((EventType.Connect,[]));return new(this);}
        internal void Send(byte[] packet){var request=SyncTransferWire.Decode(packet);Requests.Add(request);events.Enqueue((EventType.Receive,(Reply??throw new Exception("Missing fixture reply"))(request)));}
        public bool TryService(out (EventType type,byte[] packetData)? data){data=events.Count>0?events.Dequeue():null;return data!=null;}
        public void Destroy(){Destroyed++;events.Clear();}
        public void Dispose()=>Disposed++;
        internal static void Reset(){Created=Destroyed=Disposed=Disconnects=0;Requests.Clear();Reply=null;}
    }
}
namespace MegaCrit.Sts2.Core.Modding
{
    public enum ModSource{Local=1,Workshop=2}
    public class ModManifest{public string? id;}
    public class Mod{public ModManifest? manifest;public string path="";}
    public static class ModManager{public static IEnumerable<Mod> GetLoadedMods()=>throw new Exception("Installation access forbidden");}
}
namespace MegaCrit.Sts2.Core.Saves
{
    public class SaveManager
    {
        public static SaveManager Instance{get;}=new();
        public void SaveSettings()=>throw new Exception("Real settings write forbidden in fixture");
    }
    public interface ISaveStore{string GetFullPath(string name);}
    public class SettingsSaveMod{public string Id{get;set;}="";public MegaCrit.Sts2.Core.Modding.ModSource Source{get;set;}}
    public static class JsonSerializationUtility{public static JsonTypeInfo<T> GetTypeInfo<T>()=>throw new Exception("Apply serialization forbidden");}
}
namespace Sts2LanCoop.Mod
{
    static class ModSyncSteam
    {
        public static bool Available=>false;
        public static Task<string> Download(SceneTree tree,SyncMod mod,Action<string> progress,CancellationToken stop)=>throw new Exception("External downloads forbidden");
    }
}
