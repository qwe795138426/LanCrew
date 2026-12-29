using HarmonyLib;
using Sts2LanCoop.Core;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LanCrew;
public static partial class Plugin
{
    static void SetOutcome(RunCatalog c,RunEntry e,Outcome state){
        RequireCurrent(c,e);
        var path=NotePath(c,e);
        if(File.Exists(path))Plain(path);
        var temp=path+"."+Guid.NewGuid().ToString("N");
        try {
            using(var file=File.Open(temp,FileMode.CreateNew,System.IO.FileAccess.Write))
                JsonSerializer.Serialize(file,Note(e,state));
            RequireCurrent(c,e);
            File.Move(temp,path,true);
        }finally{File.Delete(temp);}
    }
    // Resolve the current profile on the game thread. Never search other accounts/profiles by seed.
    static string? HistoryDirectory(RunCatalog c){
        try {
            var saves=Path.GetDirectoryName(Prop<string>("SaveLibrary","WorkingPath"))!;
            var scope=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(saves)))[..16];
            if(Path.GetFileName(c.RootPath)!=scope)return null;
            var relay=AccessTools.TypeByName("Sts2ModCompatibility.Mod.RelayCoordinator");
            if(relay!=null && AccessTools.Property(relay,"Active")?.GetValue(null) is not false)return null;
            return Path.Combine(saves,"history");
        }catch(Exception){return null;}
    }
    static RunEntry[] Candidates(RunCatalog c,ulong owner,string? directory){
        var items=InspectCatalog(c);
        return items.Select(i=>i.Entry).OfType<RunEntry>().Where(e=>e.Owner==owner&&StatusOf(c,e,directory,items)==Outcome.Open)
            .OrderByDescending(e=>e.SavedAt).ToArray();
    }
    static bool Archived(RunCatalog c,RunEntry e)=>StatusOf(c,e,HistoryDirectory(c),InspectCatalog(c))!=Outcome.Open;

    // Defeat history exists before the player chooses retry. Only an explicit, completed keep-and-leave counts.
    internal sealed record DefeatTicket(long Generation,RunCatalog Catalog,RunEntry Entry,object Choice);
    internal static void DefeatStart(object __0,bool __1,bool __2,out DefeatTicket? __state){
        __state=null;
        if(__1||__2||watched==null)return;
        try {
            object? Field(string name)=>AccessTools.Field(__0.GetType(),name).GetValue(__0);
            if(!Active||!ReferenceEquals(Field("Service"),watched)||Field("Host") is not true || Field("Operating") is not false ||
               Field("Entry") is not RunEntry e || e.Owner!=Settings.PlayerId || Field("Key") as string!=Source(e) ||
               !ReferenceEquals(AccessTools.Field(Mod("RunEndFlow"),"_decision").GetValue(null),__0))return;
            __state=new(session,Catalog,e,__0);
        }catch(Exception ex){Console.Error.WriteLine(ex.GetBaseException().Message);}
    }
    internal static void DefeatResult(DefeatTicket? __state,ref Task __result){
        if(__state!=null)__result=FinishDefeat(__result,__state);
    }
    static async Task FinishDefeat(Task task,DefeatTicket ticket){
        await task;
        Guard(()=>{
            if(session!=ticket.Generation||Active||Prop<bool>("RunEndFlow","Pending")||Catalog.RootPath!=ticket.Catalog.RootPath ||
               AccessTools.Field(ticket.Choice.GetType(),"Leaving").GetValue(ticket.Choice) is not true)return;
            SetOutcome(ticket.Catalog,ticket.Entry,Outcome.Defeat);
        });
    }
    // A guarded victory may return before Complete. Only the live host notice can bind
    // that history to a selected ID in a fork. Offline scans and recovery never do this.
    static bool ConfirmBranchVictory(RunCatalog c,RunEntry entry,string directory){
        if(!Active || watched==null || !GameEnded("victory"))return false;
        RequireCurrent(c,entry);
        var run=ValidateSnapshot(entry,c.ReadPayload(entry));
        return BranchHost(entry,Outcome.Victory,run.WinTime) &&
            FinalHistory(c,entry,directory,out var result) && result==Outcome.Victory;
    }
    static Task<bool> WaitForEnding(RunCatalog c,RunEntry entry,long generation)=>WaitForResult(c,entry,generation,false);
    static bool CurrentEnding(RunCatalog c,RunEntry entry,long generation,long subscription)=>
        session==generation && connection==subscription && Active && watched!=null &&
        ReferenceEquals(watched,Prop<object?>("LanSession","HostedService")) && Catalog.RootPath==c.RootPath &&
        Settings.PlayerId==entry.Owner && Prop<RunEntry?>("SaveLibrary","ActiveEntry") is {} live && RunCatalog.SameRevision(live,entry);

    // Recovery may follow a late save. A live victory callback belongs to exactly one revision.
    static async Task<bool> WaitForResult(RunCatalog c,RunEntry entry,long generation,bool liveNotice){
        var subscription=connection;
        var directory=HistoryDirectory(c);
        bool Current()=>liveNotice ? CurrentEnding(c,entry,generation,subscription) :
            session==generation && Catalog.RootPath==c.RootPath && Settings.PlayerId==entry.Owner;
        for(int attempt=0;attempt<=6;attempt++){
            if(attempt!=0)await Task.Delay(300);
            if(!Current())return true;
            try {
                // Only file IO and JSON on the preview worker. Recheck host state after every await.
                var scan=await ScanAsync(()=>{
                    if(c.IsRetired(entry.Id,""))return (Done:true,Branch:false);
                    var current=c.Read(entry.Id);
                    if(current.SourceKey!=entry.SourceKey || current.Owner!=entry.Owner ||
                       (liveNotice && !RunCatalog.SameRevision(current,entry)))return (Done:true,Branch:false);
                    var items=InspectCatalog(c);
                    var done=StatusOf(c,current,directory,items)!=Outcome.Open;
                    return (Done:done,Branch:liveNotice && !done && directory!=null && NeedsLocalOutcome(c,current,items));
                },CancellationToken.None);
                if(!Current() || scan.Done)return true;
                if(scan.Branch && directory!=null && HistoryDirectory(c)==directory && ConfirmBranchVictory(c,entry,directory)){
                    // The host may have rebound during validation, even to the same service and revision.
                    if(Current())SetOutcome(c,entry,Outcome.Victory);
                    return true;
                }
            }catch(Exception) when(liveNotice){ /* In-flight or unreadable evidence is not a result. */ }
        }
        return false;
    }
}
