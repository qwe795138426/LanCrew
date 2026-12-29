using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using Sts2LanCoop.Core;
using System.Reflection;
using Sts2LanCoop.Mod;

namespace LanCrew;
[ModInitializer(nameof(Init))]
public static partial class Plugin
{
    static Type Mod(string name) => typeof(RunCatalog).Assembly.GetType("Sts2LanCoop.Mod."+name,true)!;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string,string),PropertyInfo> properties=new();
    static T Prop<T>(string type,string key) => (T)properties.GetOrAdd((type,key),static k=>Mod(k.Item1).GetProperty(k.Item2)!).GetValue(null)!;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string,string),MethodInfo> methods=new();
    static object? Call(string type,string name,params object?[] args) => methods.GetOrAdd((type,name),static k=>AccessTools.Method(Mod(k.Item1),k.Item2)).Invoke(null,args);
    static bool Active => LanSession.Active;
    static LanSettings Settings => LanSession.Settings;
    static RunCatalog Catalog => SaveLibrary.Catalog;
    static string lastError="";
    static long lastErrorTime;
    static void Guard(Action work) { try { work(); } catch(Exception e) {
        var message=e.GetBaseException().Message;var now=System.Environment.TickCount64;
        if(lastError==message && now-lastErrorTime<10000)return;
        lastError=message;lastErrorTime=now;Console.Error.WriteLine("[LanCrew] "+message);
    } }
    public const string Version = "0.8.18";
    internal const string Owner = "local.sts2.lancrew";
    private static int initialized;
    public static void Init()
    {
        if (Interlocked.CompareExchange(ref initialized, 1, 0) != 0) return;
        var h = new Harmony(Owner);
        var installing = false;
        try
        {
            var directory = Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!;
            var mods = Path.GetFullPath(Path.Combine(directory, ".."));
            if (Conflict(mods) is { } conflict) throw new InvalidOperationException(conflict);
            if (BuildProblem(Path.Combine(mods, "..", "release_info.json")) is {} problem)
                throw new InvalidOperationException(problem);
            installing = true;
            h.PatchAll(typeof(Plugin).Assembly);
            foreach(var method in new[]{"OnHeartbeatReceived","OnPacketLost"})
                h.Patch(AccessTools.Method(typeof(MegaCrit.Sts2.Core.Multiplayer.Quality.ConnectionStats),method),
                    prefix:new HarmonyMethod(typeof(Plugin),nameof(SampleBefore)),postfix:new HarmonyMethod(typeof(Plugin),nameof(Sample)));
            LanRuntime.Attach();
            Console.WriteLine($"[LanCrew] {Version} 已启用。入房 6，SL 3，模组同步 2。");
        }
        catch(Exception e)
        {
            if (installing) h.UnpatchAll(h.Id);
            Console.Error.WriteLine("[LanCrew] 初始化失败，已停用。" + e);
            throw;
        }
    }
    internal static string? Conflict(string? mods = null)
    {
        var own = typeof(Plugin).Assembly;
        var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a != own &&
            new[]{"LanCrew", "sts2_lan_coop", "Sts2LanLinux"}.Contains(a.GetName().Name, StringComparer.OrdinalIgnoreCase));
        var evidence=loaded==null?null:"已加载程序集 "+loaded.GetName().Name;
        if (mods != null && Directory.Exists(mods))
        {
            foreach (var dir in Directory.EnumerateDirectories(mods).Prepend(mods))
            {
                if (new[]{"sts2_lan_coop", "Sts2LanLinux", "LanCrew"}.FirstOrDefault(id =>
                    (id != "LanCrew" || !Path.GetFullPath(dir).Equals(Path.GetDirectoryName(own.Location), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) &&
                    (File.Exists(Path.Combine(dir,id+".json")) || File.Exists(Path.Combine(dir,id+".dll")))) is {} found)
                    evidence ??= "mods 内存在 "+found+" 的清单或 DLL";
            }
        }
        return evidence!=null ? $"检测到旧版或重复 LAN 模组（本机{evidence}）。请退出游戏，将 sts2_lan_coop、Sts2LanLinux、旧 LanCrew 移出 mods，仅保留新版 LanCrew。不要删除 user://sts2_lan_coop。" : null;
    }
    // A late native callback must not queue another history scan or show another warning.
    static (long Session,long Connection,string Id,string Revision,string Kind)? lastEndingNotice;
    static bool ClaimEndingNotice(RunEntry entry,string kind){
        var key=(session,connection,entry.Id,entry.Revision,kind);
        if(lastEndingNotice==key)return false;
        lastEndingNotice=key;return true;
    }
    internal const string CleanupNotice="本局已结束，存档清理未完成。请返回存档管理或重启重试。";
    internal static bool EndingNotice(Node __0,string __1,ref string __2){
        if(__1!="存档清理待重试" || !(__2==CleanupNotice || __2.StartsWith(CleanupNotice+"\n",StringComparison.Ordinal) ||
            __2.StartsWith("主机已确认放弃，本局归档清理未完成。\n",StringComparison.Ordinal)))return true;
        __2=CleanupNotice;
        try {
            if(Active && watched!=null && Prop<RunEntry?>("SaveLibrary","ActiveEntry") is {} entry){
                var catalog=Catalog;RequireCurrent(catalog,entry);
                if(!ClaimEndingNotice(entry,"cleanup"))return false;
                // Complete writes a revision-bound note before retirement. No sibling scan needed.
                if(StatusOf(catalog,entry,null,[])!=Outcome.Open)__2="本局已结束，存档清理未完成。可在「存档管理 → 已结束」找回本局。";
            }
        }catch(Exception){ /* Keep the generic retry guidance. */ }
        return true;
    }
    static void ShowUnconfirmed(string text)=>NativeUi.Notice(((SceneTree)Engine.GetMainLoop()).Root,"续玩存档已保留",text);
    internal static async Task GuardedVictory(MegaCrit.Sts2.Core.Saves.SerializableRun run){
        const string uncertain="暂未核实最终结局，存档已保留。若仍有后续章节可继续，确认完结后可在「存档管理」中标记已结束。";
        try {
            var source=RunStorage.Key(run);
            if(!Active || watched==null || !ReferenceEquals(watched,Prop<object?>("LanSession","HostedService")) ||
               Prop<RunEntry?>("SaveLibrary","ActiveEntry") is not {Kind:RunKind.Lan} entry ||
               entry.Owner!=Settings.PlayerId || Source(entry)!=source || !ClaimEndingNotice(entry,"uncertain"))return;
            var c=Catalog;var generation=session;var subscription=connection;
            if(Prop<bool>("RunStateTrust","Trusted") && await WaitForResult(c,entry,generation,true))return;
            if(CurrentEnding(c,entry,generation,subscription))ShowUnconfirmed(uncertain);
        }catch(Exception){Console.Error.WriteLine("[LanCrew] 结局复核未完成，保留存档。");}
    }
}
