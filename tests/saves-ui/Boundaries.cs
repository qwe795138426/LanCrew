// Only UI/engine/session boundaries. The linked browser, filter, preview and RunCatalog are production source.
using Godot;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
namespace HarmonyLib { public class Unused{} }
namespace Godot { public static class ChildCount { public static int GetChildCount(this Node n)=>n.GetChildren().Length; } }
namespace MegaCrit.Sts2.Core.Nodes.GodotExtensions { public class NButton:Button { public bool IsEnabled=>!Disabled; } }
namespace MegaCrit.Sts2.Core.Nodes.Screens.MainMenu {
    public class NMultiplayerSubmenu:Control{}
    public class NMainMenu { public Stack SubmenuStack=new(); public void RefreshButtons(){} }
    public class Stack { public T GetSubmenuType<T>() where T:new()=>new();public void Push(Control c){} }
}
namespace MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect { public class NCharacterSelectScreen:Control { public void InitializeSingleplayer(){} } }
namespace MegaCrit.Sts2.Core.Nodes { public class NGame { public static NGame? Instance=>null;public NMainMenu MainMenu=new(); } }
namespace Sts2LanCoop.Core {
    public class AdmissionMessage { public bool Running{get;init;}public bool Resume{get;init;}public int Count{get;init;} }
    public sealed record SyncMod {
        public string Id{get;init;}="";public string Version{get;init;}="";public string Fingerprint{get;init;}="";
        public string? Unavailable{get;init;}public bool Loaded{get;init;}public bool Gameplay{get;init;}
        public List<string> Dependencies{get;init;}=[];
    }
}
namespace Sts2LanCoop.Mod {
    static class LanSession {
        public sealed class Config { public ulong PlayerId=42; }
        public static Config Settings=new();public static int Hosts;
        public static Task Host(NMultiplayerSubmenu menu,RunEntry? resume=null){Hosts++;return Task.CompletedTask;}
    }
    static partial class RunStorage {
        public sealed class Slot { public bool HasConflict()=>false; }
        public static Slot Lease=new();public static void RequireIdle(){}
        public static string ResolveWorkingConflict()=>throw new Exception("Unexpected real-slot action");
    }
    static class SaveLibrary {
        public static RunCatalog Catalog=null!;
        public static void Rename(string id,string name)=>Catalog.Rename(id,name);
        public static void Delete(string id,string? revision)=>throw new Exception("Unexpected delete");
    }
    static class ReloadUi { public static void Notice(string message)=>throw new Exception(message); }
}
namespace LanCrew {
    public static partial class Plugin {
        public static ManualResetEventSlim? ScanGate;public static int MetadataReads;
        static RunCatalog Catalog=>SaveLibrary.Catalog;
        static LanSession.Config Settings=>LanSession.Settings;
        static string? HistoryDirectory(RunCatalog c)=>c.RootPath==Catalog.RootPath?System.IO.Path.GetFullPath("history"):null;
        public static void PreserveKey(RunCatalog c,ref RunEntry e){}
        public static bool Pin(RunCatalog c,RunEntry e,ref string[] p)=>true;
        public static byte[] ReadSyncJson(string path){
            if(System.IO.Path.GetFileName(path)=="manifest.json"){Interlocked.Increment(ref MetadataReads);ScanGate?.Wait();}
            return File.ReadAllBytes(path);
        }
        static void Guard(Action action)=>action();
        public static int PanelScalePercent=>100;
        public static void TrackPage(Control p){}
        public static bool EndingNotice(Node n,string t,ref string x)=>true;
        public static void Toast(Control p,string text){}
    }
}
