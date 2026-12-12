using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using Sts2LanCoop.Core;
using System.Reflection;
using System.Security.Cryptography;

namespace LanCrew;
[ModInitializer(nameof(Init))]
public static partial class Plugin
{
    static Type Mod(string name) => typeof(RunCatalog).Assembly.GetType("Sts2LanCoop.Mod."+name,true)!;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string,string),PropertyInfo> properties=new();
    static T Prop<T>(string type,string key) => (T)properties.GetOrAdd((type,key),static k=>Mod(k.Item1).GetProperty(k.Item2)!).GetValue(null)!;
    static object? Call(string type,string name,params object?[] args) => AccessTools.Method(Mod(type),name).Invoke(null,args);
    static bool Active => Prop<bool>("LanSession","Active");
    static LanSettings Settings => Prop<LanSettings>("LanSession","Settings");
    static RunCatalog Catalog => Prop<RunCatalog>("SaveLibrary","Catalog");
    static void Guard(Action work) { try { work(); } catch(Exception e) { Console.Error.WriteLine("[LanCrew] "+e.GetBaseException().Message); } }
    public static void Init()
    {
        var corePath=typeof(RunCatalog).Assembly.Location;
        try {
            var info=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(corePath)!,"..","..","release_info.json"));
            if(!CheckBuild(info))throw new InvalidOperationException("游戏版本未经验证");
            foreach(var pair in new[]{("RunStateTrust","Trusted"),("SaveLibrary","ActiveEntry"),("SaveLibrary","Catalog"),("LanSession","Settings"),("NativePage","Body")})
                if(Mod(pair.Item1).GetProperty(pair.Item2)==null)throw new MissingMemberException(pair.Item2);
        }catch(Exception ex){Console.Error.WriteLine("[LanCrew] 自检未通过，已停用："+ex.Message);return;}
        using var dll=File.OpenRead(corePath);
        if(Convert.ToHexString(SHA256.HashData(dll))!="999AB055B9D78DF3FC659B75C3760D8AACCD3DBD1B32D9E20D28A30A5BFF1493") { Console.WriteLine("[LanCrew] Unsupported LAN build"); return; }
        var h=new Harmony("local.sts2.lancrew");
        void Hook(Type t,string name,string handler,bool before=false) {
            var hm=new HarmonyMethod(typeof(Plugin),handler);
            h.Patch(AccessTools.Method(t,name),prefix:before?hm:null,postfix:before?null:hm);
        }
        try {
            Hook(typeof(RunCatalog),"Commit",nameof(PreserveKey),true);
            Hook(Mod("RunStorage"),"Matches",nameof(MatchBranch),true);
            Hook(typeof(RunCatalog),"Prune",nameof(Pin),true);
            Hook(Mod("MultiplayerUi"),"Attach",nameof(Menu));
            Hook(Mod("LanPanel"),"ShowSlots",nameof(Inspect));
            h.Patch(Mod("LanPanel").GetConstructors(BindingFlags.NonPublic|BindingFlags.Instance).Single(),postfix:new HarmonyMethod(typeof(Plugin),nameof(AddWait)));
            Hook(Mod("SavedRolePicker"),"UpdateSelection",nameof(Role),true);
            Hook(Mod("LanPanel"),"ApplySettings",nameof(SaveOptions));
            Hook(Mod("QuickReload"),"StartHost",nameof(BeforeReload),true);
            Hook(Mod("LanSession"),"Begin",nameof(Begin));
            Hook(Mod("LanSession"),"End",nameof(End));
            Hook(Mod("LanSession"),"Host",nameof(Watch));
            Hook(Mod("RunStateTrust"),"Mark",nameof(Diverged));
            Hook(typeof(MegaCrit.Sts2.Core.Multiplayer.Quality.ConnectionStats),"OnHeartbeatReceived",nameof(Sample));
            Hook(typeof(MegaCrit.Sts2.Core.Multiplayer.Quality.ConnectionStats),"OnPacketLost",nameof(Sample));
            Console.WriteLine("[LanCrew] Ready");
        } catch(Exception e){ h.UnpatchAll(h.Id); Console.Error.WriteLine("[LanCrew] Disabled: "+e); return; }
        Guard(RegisterChat);
    }
    static Control Button(Node parent,string name,string title,Action click) {
        var a=Activator.CreateInstance(Mod("UiAction"),parent,title,click,name)!;
        return (Control)a.GetType().GetProperty("Node")!.GetValue(a)!;
    }
    static void Notice(Node owner,string msg) => Call("NativeUi","Notice",owner,"同行",msg);
    static void Menu(Control __0) => Guard(()=>{
        var holder=__0.GetNode<Control>("LanCards/CardLayout");
        if(holder.HasNode("Reopen"))return;
        Guard(LoadOptions);
        bool checkedMarker=false;
        void CheckMarker(){
            if(checkedMarker||!holder.IsVisibleInTree()||Active||dialog)return;
            checkedMarker=true;_=Interrupted(__0);
        }
        holder.VisibilityChanged+=CheckMarker;CheckMarker();
        void Launch(RunEntry entry) {
            if(Active || !__0.IsVisibleInTree())return;
            Call("LanSession","Host",__0,null,entry);
        }
        Button(holder,"Reopen","重建上局",()=>{
            try {
                Call("RunStorage","RequireIdle"); Call("SaveLibrary","ImportWorking");
                var last=Catalog.Inspect().Select(i=>i.Entry).OfType<RunEntry>().Where(x=>x.Owner==Settings.PlayerId).MaxBy(x=>x.SavedAt);
                if(last==null)Notice(__0,"还没有可继续的房主存档。");else Launch(last);
            }catch(Exception e){ Notice(__0,e.GetBaseException().Message); }
        }).Position=new Vector2(24,760);
        Button(holder,"History","存档管理",()=>{
            try { History(__0,Launch); } catch(Exception e){Notice(__0,e.GetBaseException().Message);}
        }).Position=new Vector2(804,760);
        Call("NativeUi","FocusLoop",__0);
        void Describe(string card,string text) {
            var label=holder.GetNode<MegaCrit.Sts2.addons.mega_text.MegaRichTextLabel>(card+"/%Description");
            label.Text=text;
        }
        Describe("CreateLan",$"2 至 4 人 · UDP {Settings.HostPort}\n"+(string.IsNullOrWhiteSpace(Settings.ExternalEndpoint)?"局域网房间":"已配置公网邀请"));
        Describe("JoinLan",Settings.RecentConnections.Any()?"最近连接已保留\n查看房间或等待续局":"输入地址或等待续局");
        var entry=Catalog.Inspect().Select(i=>i.Entry).OfType<RunEntry>().Where(x=>x.Owner==Settings.PlayerId).MaxBy(x=>x.SavedAt);
        if(entry!=null)Describe("ContinueLan",$"第 {entry.Act} 幕 · 第 {entry.Floor} 层\n{entry.PlayerCount} 人 · {entry.SavedAt.ToLocalTime():MM-dd HH:mm}");
    });
}
