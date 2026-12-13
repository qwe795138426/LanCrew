using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;
using System.Text.Json;
namespace LanCrew;
public static partial class Plugin
{
    static INetHostGameService? watched;
    static string status="";
    static long until;
    static void Report(string message) {
        status=message;until=System.Environment.TickCount64+15000;
        Console.WriteLine("[LanCrew] "+message);
    }
    static void Watch(INetHostGameService __result)=>Guard(()=>{
        Unwatch();watched=__result;watched.ClientDisconnected+=Lost;
    });
    static void Unwatch(){
        if(watched!=null)watched.ClientDisconnected-=Lost;
        watched=null;status="";until=0;disconnected=false;
    }
    static void Lost(ulong id,NetErrorInfo error)=>Guard(()=>{
        if(!Active||watched==null||!RunManager.Instance.IsInProgress)return;
        var entry=Prop<RunEntry?>("SaveLibrary","ActiveEntry");
        if(entry!=null&&!entry.Slots.Any(s=>s.NativeId==id))return;
        disconnected=true;
        _=Checkpoint(watched,entry,SaveManager.Instance.CurrentRunSaveTask);
    });
    static async Task Checkpoint(INetHostGameService host,RunEntry? entry,Task? pending) {
        try {
            var c=Catalog;
            void Save(RunEntry e){
                if(e.Owner!=Settings.PlayerId)throw new IOException("房主身份不匹配");
                Backup(c,e,"断线");
                Report($"队友离线 · 最近保存点已备份：第 {e.Act} 幕 {e.Floor} 层");
            }
            if(entry!=null)Save(entry);
            else Report("队友离线 · 暂无完整保存点");
            if(pending!=null)await pending;
            if(!ReferenceEquals(host,watched)||!Active||Catalog.RootPath!=c.RootPath||!Prop<bool>("RunStateTrust","Trusted"))return;
            var next=Prop<RunEntry?>("SaveLibrary","ActiveEntry");
            if(next!=null&&(entry==null||entry.Id==next.Id&&entry.Revision!=next.Revision))Save(next);
        }catch(Exception e){Console.Error.WriteLine(e);if(ReferenceEquals(host,watched))Report("断线备份未完成，请检查存档库");}
    }
    static void Diverged()=>Guard(()=>{
        if(!Active||Prop<bool>("RunStateTrust","Trusted"))return;
        Report("已失步，请停止操作并重新组队");
        if(watched!=null && Prop<RunEntry?>("SaveLibrary","ActiveEntry") is {} e && e.Owner==Settings.PlayerId)Backup(Catalog,e,"失步");
    });
    static RunCatalog Vault(RunCatalog c)=>new(Plain(Directory.CreateDirectory(Path.Combine(c.RootPath,"crew-backups")).FullName));
    static string Star(RunCatalog vault,RunEntry e)=>Path.Combine(vault.RootPath,e.Id,"favorite");
    static bool Favorite(RunCatalog vault,RunEntry e)=>File.Exists(Star(vault,e));
    static void Toggle(RunCatalog vault,RunEntry e) {
        if(vault.Read(e.Id).Revision!=e.Revision)throw new IOException("备份发生变化");
        var file=Star(vault,e);
        if(File.Exists(file))File.Delete(file);else File.Open(file,FileMode.CreateNew,System.IO.FileAccess.Write).Dispose();
    }

    static bool Automatic(RunCatalog v,RunEntry e)=>e.Name.StartsWith("自动 · ",StringComparison.Ordinal)
        && e.SourceKey.StartsWith(Prefix+e.Id+":",StringComparison.Ordinal) && !Favorite(v,e);
    static void DeleteBackup(RunCatalog c,RunEntry item,ulong owner){
        var vault=Vault(c);var current=vault.Read(item.Id);
        if(current.Owner!=owner||current.Revision!=item.Revision||Favorite(vault,current))
            throw new IOException("备份已变化、已收藏或不属于当前房主。");
        vault.Retire(current.Id,current.Revision,"deleted");
    }
    static void TrimVault(RunCatalog v,ulong owner) {
        var items=v.List().Where(e=>e.Owner==owner && Automatic(v,e)).OrderByDescending(e=>e.SavedAt).ToArray();
        if(items.Length<=AutoLimit)return;
        // Do not evict an older recovery point on the strength of a broken newer one.
        foreach(var e in items.Take(AutoLimit))v.ReadPayload(e);
        foreach(var e in items.Skip(AutoLimit))
            if(!Favorite(v,e))v.Retire(e.Id,e.Revision,"rotated");
    }
    static SerializableRun ValidateSnapshot(RunEntry entry,byte[] bytes){
        var run=(SerializableRun)Call("SaveLibrary","Decode",bytes,false)!;
        Call("SaveLibrary","ValidateRun",run);
        if(Source(entry)!=(string)Call("RunStorage","Key",run)! || run.Players.Count!=entry.PlayerCount ||
            !run.Players.Select(p=>p.NetId).Order().SequenceEqual(entry.Slots.Select(s=>s.NativeId).Order()))
            throw new IOException("存档实际来源或角色不匹配，未生成副本。");
        return run;
    }
    static RunEntry Restore(RunCatalog c,RunEntry e,ulong owner) {
        var v=Vault(c);var current=v.Read(e.Id);
        if(current.Revision!=e.Revision||current.Owner!=owner||string.IsNullOrEmpty(Source(current)))throw new IOException("备份或身份已变化。");
        var bytes=v.ReadPayload(current);
        ValidateSnapshot(current,bytes);
        var id=Guid.NewGuid().ToString("N");
        return c.Commit(current with {Id=id,SourceKey=Prefix+id+":"+Source(current),Name=$"恢复 · {e.Act}幕 {e.Floor}层 · {DateTime.Now:MM-dd HH:mm}"},bytes);
    }
    static bool CheckBuild(string file) {
        using var info=JsonDocument.Parse(File.ReadAllBytes(file));
        var root=info.RootElement;
        return root.GetProperty("version").GetString()=="v0.115.0" && root.GetProperty("commit").GetString()=="5b7e59a8";
    }
}
