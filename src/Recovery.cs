using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using System.Text.Json;
namespace LanCrew;
public static partial class Plugin
{
    static INetHostGameService? watched;
    static string status="";
    static long until;
    static void Report(string message) {
        status=message;until=System.Environment.TickCount64+15000;
        // UI status is not a log payload: callers may include private save context.
        Console.WriteLine("[LanCrew] recovery category=status stage=notice");
    }
    static Action? detach;
    static long connection;
    internal static void Watch(INetHostGameService __result)=>Guard(()=>{
        Unwatch();watched=__result;
        var subscription=connection;
        void OnLost(ulong id,NetErrorInfo error){if(subscription==connection){NetworkDiagnosis.Advisory(()=>DisconnectNetwork(id,error));Lost(id,error);}}
        __result.ClientDisconnected+=OnLost;
        detach=()=>__result.ClientDisconnected-=OnLost;
    });
    static void Unwatch(){
        pendingPrompt=interruption=null;autoRebuild=false;connection++;var remove=detach;detach=null;
        watched=null;status="";until=0;departures.Clear();
        if(remove!=null)Guard(remove);
    }
    static void Lost(ulong id,NetErrorInfo error)=>Guard(()=>{
        var manager=RunManager.Instance;
        if(watched==null||!Active||!manager.IsInProgress||decision?.Leaving==true||manager.IsCleaningUp||
            manager.HasRunEnded||manager.IsGameOver||manager.IsAbandoned||RunEndFlow.Pending||!ReferenceEquals(manager.NetService,watched))return;
        var entry=SaveLibrary.ActiveEntry;
        if(id==1 || manager.DebugOnlyGetState()?.Players.Any(p=>p.NetId==id)!=true || entry!=null&&!entry.Slots.Any(s=>s.NativeId==id))return;
        var lost=TrackLoss(id);
        if(lost==null)return;
        bool prompt=!dialog && RoomDeparture.Unexpected(error) && !QuickReload.Busy && RunStateTrust.Trusted;
        InvalidateApproval();
        _=OnInterrupted(lost,entry,SaveManager.Instance.CurrentRunSaveTask,prompt);
    });
    static Interruption? pendingPrompt;
    static async Task OnInterrupted(Interruption lost,RunEntry? entry,Task? pending,bool prompt){
        pendingPrompt=prompt?lost:null;
        try {
            var saved=await Checkpoint(lost.Connection,entry,pending);
            if(saved==null || !ReferenceEquals(lost,pendingPrompt) || !ReferenceEquals(lost,interruption))return;
            // Leave the native ENet disconnect callback before touching the scene or ending the service.
            var game=MegaCrit.Sts2.Core.Nodes.NGame.Instance!;
            await game.ToSignal(game.GetTree(),SceneTree.SignalName.ProcessFrame);
            if(ReferenceEquals(lost,pendingPrompt) && StillMissing(lost) && SaveLibrary.ActiveEntry is {} active &&
                RunCatalog.SameRevision(saved,active) && !dialog && RunStateTrust.Trusted && !QuickReload.Busy)
                await Decide(true,Restart.Recover);
        }catch(Exception ex){Console.Error.WriteLine("[LanCrew] recovery category=interruption stage=async type="+ex.GetType().Name);}
        finally{if(ReferenceEquals(lost,pendingPrompt))pendingPrompt=null;}
    }
    static async Task<RunEntry?> Checkpoint(long subscription,RunEntry? entry,Task? pending) {
        var generation=session;
        try {
            if(subscription!=connection||watched==null||!Active)return null;
            var c=Catalog;var owner=Settings.PlayerId;
            void Save(RunEntry e){
                if(e.Owner!=Settings.PlayerId)throw new IOException("房主身份不匹配");
                Backup(c,e,"断线");
                Report("队友离线 · 最近保存点已备份");
                Console.WriteLine("[LanCrew] recovery category=disconnect-backup stage=complete");
            }
            bool retry=false;
            if(entry==null)Report("队友离线 · 暂无完整保存点");
            else try{Save(entry);}
            catch(Exception ex) when(pending!=null){
                retry=true;Console.Error.WriteLine("[LanCrew] recovery category=disconnect-backup stage=pending type="+ex.GetType().Name);
                Report("断线备份未完成，等待当前保存结束");
            }
            if(pending==null)return entry;
            await pending;
            if(subscription!=connection||session!=generation||watched==null||!Active||Settings.PlayerId!=owner||Catalog.RootPath!=c.RootPath||!Prop<bool>("RunStateTrust","Trusted"))return null;
            var next=Prop<RunEntry?>("SaveLibrary","ActiveEntry");
            if(next!=null&&(entry==null||entry.Id==next.Id&&entry.SourceKey==next.SourceKey&&(retry||entry.Revision!=next.Revision))){Save(next);return next;}
            return !retry && next?.Revision==entry?.Revision?entry:null;
        }catch(Exception e){Console.Error.WriteLine("[LanCrew] recovery category=disconnect-backup stage=checkpoint type="+e.GetType().Name);if(session==generation&&subscription==connection&&watched!=null&&Active)Report("断线备份未完成，请检查存档库");return null;}
    }
    internal static void Diverged()=>Guard(()=>{
        if(!Active||Prop<bool>("RunStateTrust","Trusted"))return;
        var generation=QuickReload.RoomGeneration;
        InvalidateApproval();
        if(generation!=QuickReload.RoomGeneration || !Active)return;
        Report(RunStateTrust.Warning);
        if(watched!=null && Prop<RunEntry?>("SaveLibrary","ActiveEntry") is {} e && e.Owner==Settings.PlayerId){
            try{Backup(Catalog,e,RunStateTrust.ProtectiveStop?"SL 中止":"失步");}
            catch(Exception ex){Console.Error.WriteLine("[LanCrew] recovery category=protection-backup stage=divergence type="+ex.GetType().Name);}
        }
    });
    static RunCatalog Vault(RunCatalog c)=>new(Plain(Directory.CreateDirectory(Path.Combine(c.RootPath,"crew-backups")).FullName));
    static string Star(RunCatalog vault,RunEntry e)=>Path.Combine(vault.RootPath,e.Id,"favorite");
    static bool Favorite(RunCatalog vault,RunEntry e)=>File.Exists(Star(vault,e));
    static void Toggle(RunCatalog vault,RunEntry e) {
        if(vault.Read(e.Id).Revision!=e.Revision)throw new IOException("备份发生变化");
        var file=Star(vault,e);
        if(File.Exists(file))File.Delete(file);else File.Open(file,FileMode.CreateNew,System.IO.FileAccess.Write).Dispose();
    }

    static bool IsAutoEntry(RunEntry e)=>e.Name?.StartsWith("自动 · ",StringComparison.Ordinal)==true
        && e.SourceKey?.StartsWith(Prefix+e.Id+":",StringComparison.Ordinal)==true;
    static bool Automatic(RunCatalog v,RunEntry e)=>IsAutoEntry(e)&&!Favorite(v,e);
    static void DeleteBackup(RunCatalog c,RunEntry item,ulong owner){
        var vault=Vault(c);var current=vault.Read(item.Id);
        if(current.Owner!=owner||current.Revision!=item.Revision||Favorite(vault,current))
            throw new IOException("备份已变化、已收藏或不属于当前房主。");
        RetireBackup(vault,current,"deleted");
    }
    static void RequireNoPendingCleanup(RunCatalog vault)=>vault.InspectRetired();
    static void RetireBackup(RunCatalog vault,RunEntry entry,string reason){
        RequireNoPendingCleanup(vault);
        // Recheck even after a delete confirmation or rotation scan; damaged copies stay visible.
        _=SaveBrowse.Preview(vault,entry);
        vault.Retire(entry.Id,entry.Revision,reason);
    }
    static void TrimVault(RunCatalog v,RunEntry verified) {
        // Both new and reused copies have already passed Backup's readback. Rotation
        // is best effort; never pass its file/manifest exception to the generic Guard.
        try{
            var items=InspectCatalog(v).Select(i=>i.Entry).OfType<RunEntry>().Where(e=>e.Owner==verified.Owner && Automatic(v,e)).OrderByDescending(e=>e.SavedAt).ToArray();
            if(items.Length<=AutoLimit || !items.Any(e=>e.Id==verified.Id && e.Revision==verified.Revision))return;
            TrimVerifiedBackups(v,verified,items);
        }catch(Exception ex){Console.Error.WriteLine("[LanCrew] recovery category=backup-rotation stage=trim type="+ex.GetType().Name);}
    }
    static void TrimVerifiedBackups(RunCatalog v,RunEntry verified,RunEntry[] items) {
        ValidateSnapshot(verified,SaveBrowse.ReadCheckedPayload(v,verified));
        // Always retain the verified copy, even if another timestamp is in the future.
        int good=1;
        foreach(var e in items){
            if(e.Id==verified.Id)continue;
            try{ValidateSnapshot(e,SaveBrowse.ReadCheckedPayload(v,e));}
            catch(Exception ex) when(ex.GetBaseException() is IOException or InvalidDataException or JsonException or InvalidOperationException or UnauthorizedAccessException){continue;}
            if(++good<=AutoLimit || Favorite(v,e))continue;
            RetireBackup(v,e,"rotated");
            // Private vault has no working-slot imports or late writers. Never compact the main catalog.
            if(Path.GetFileName(v.RootPath)=="crew-backups"&&!Directory.Exists(Path.Combine(v.RootPath,e.Id)))
                File.Delete(Path.Combine(v.RootPath,"retired",e.Id+".json"));
        }
    }
    static SerializableRun ValidateSnapshot(RunEntry entry,byte[] bytes){
        var run=(SerializableRun)Call("SaveLibrary","Decode",bytes,false)!;
        Call("SaveLibrary","ValidateRun",run);
        if(Source(entry)!=(string)Call("RunStorage","Key",run)! || run.Players.Count!=entry.PlayerCount ||
            !run.Players.Select(p=>p.NetId).Order().SequenceEqual(entry.Slots.Select(s=>s.NativeId).Order()))
            throw new IOException("存档实际来源或角色不匹配，未生成副本。");
        _=SaveBrowse.Describe(entry,bytes);
        return run;
    }
    static RunEntry Restore(RunCatalog c,RunEntry e,ulong owner) {
        var v=Vault(c);var current=v.Read(e.Id);
        if(!RunCatalog.SameRevision(current,e)||current.Owner!=owner||string.IsNullOrEmpty(Source(current)))throw new IOException("备份或身份已变化。");
        var bytes=SaveBrowse.ReadCheckedPayload(v,current);
        ValidateSnapshot(current,bytes);
        var id=Guid.NewGuid().ToString("N");
        return c.Commit(current with {Id=id,SourceKey=Prefix+id+":"+Source(current),Name=$"恢复 · {e.Act}幕 {e.Floor}层 · {DateTime.Now:MM-dd HH:mm}"},bytes);
    }
    static bool CheckBuild(string file) => BuildProblem(file)==null;
    static string? BuildProblem(string file) {
        using var info=JsonDocument.Parse(ReadSyncJson(file));
        var root=info.RootElement;
        var version=root.GetProperty("version").GetString();
        var commit=root.GetProperty("commit").GetString();
        return version=="v0.115.0" && commit=="5b7e59a8" ? null :
            $"本机游戏 {LobbyDiagnostics.Field(version)} ({LobbyDiagnostics.Field(commit)})；仅支持游戏 v0.115.0 (5b7e59a8)，请核对版本和构建后重启。";
    }
}
