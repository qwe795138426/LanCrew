using HarmonyLib;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;
using System.Reflection.Emit;
using System.Security.Cryptography;

namespace LanCrew;
public static partial class Plugin
{
    // Only OnEnded can confirm a terminal result. Abandon starts asynchronous deaths.
    static bool GameEnded(string reason)=>RunManager.Instance.HasRunEnded &&
        RunManager.Instance.IsAbandoned==(reason=="abandoned");
    static bool ManagedCompletion(bool solo,bool explicitEnd,string reason)=>!solo && explicitEnd &&
        reason is "abandoned" or "victory" or "deleted-after-defeat";
    // A fork and its original share the native key. Neither can safely retire that key.
    static bool NeedsLocalOutcome(RunCatalog c,RunEntry e,IReadOnlyList<CatalogItem> items)=>
        e.SourceKey.StartsWith(Prefix+e.Id+":",StringComparison.Ordinal) || Ambiguous(c,e,items);

    // ResumeEntry identifies the selected ID for the lifetime of this host. Its original
    // revision can predate several saves, so compare the live ActiveEntry with disk separately.
    static bool BranchHost(RunEntry e,Outcome state,long winTime){
        var manager=RunManager.Instance;
        return Active && watched!=null && ReferenceEquals(watched,manager.NetService) &&
            ReferenceEquals(watched,Prop<object?>("LanSession","HostedService")) &&
            manager.HasRunEnded && manager.IsAbandoned==(state==Outcome.Abandoned) &&
            manager.WinTime==winTime && (state==Outcome.Victory?winTime>0:winTime==0) &&
            SaveManager.Instance.CurrentRunSaveTask is not {IsCompleted:false} &&
            Prop<bool>("RunStateTrust","Trusted") && e.Owner==Settings.PlayerId && e.Kind==RunKind.Lan &&
            Prop<RunEntry?>("LanSession","ResumeEntry") is {} selected && selected.Id==e.Id &&
            selected.Kind==RunKind.Lan && selected.SourceKey==e.SourceKey && selected.Owner==e.Owner &&
            Prop<RunEntry?>("SaveLibrary","ActiveEntry") is {Kind:RunKind.Lan} live && Note(live,state)==Note(e,state);
    }
    internal static bool BeforeComplete(SerializableRun __0,bool __1,bool __2,string __3){
        if(!ManagedCompletion(__1,__2,__3))return true;
        var state=__3 switch {
            "abandoned"=>Outcome.Abandoned,"victory"=>Outcome.Victory,_=>Outcome.Defeat
        };
        if(!GameEnded(__3) || !Active || watched==null || !Prop<bool>("RunStateTrust","Trusted") ||
           Prop<RunEntry?>("SaveLibrary","ActiveEntry") is not {} active || active.Owner!=Settings.PlayerId)return false;
        var key=(string)Call("RunStorage","Key",__0)!;
        if(Source(active)!=key)return false;
        var c=Catalog;
        var items=InspectCatalog(c);
        var current=items.SingleOrDefault(i=>i.Id==active.Id)?.Entry;
        if(current==null || Note(current,state)!=Note(active,state))return false;
        if(NeedsLocalOutcome(c,current,items)){
            if(!BranchHost(current,state,__0.WinTime))return false;
            ValidateSnapshot(current,c.ReadPayload(current));
            SetOutcome(c,current,state);
            return false;
        }
        if(current.SourceKey!=key)return false;
        ValidateSnapshot(current,c.ReadPayload(current));
        // Bind the confirmed result to this revision before any fallible retirement IO. A failed
        // retirement must not make the same checkpoint a crash candidate after a restart.
        SetOutcome(c,current,state);
        RequireNoPendingCleanup(c);
        PreserveCompleted(c,current);
        return true;
    }
    // Core Retire recursively deletes the directory. Keep the entire original including older
    // revisions as a non-rotating vault record. Never merge with or overwrite an existing ID.
    static void PreserveCompleted(RunCatalog c,RunEntry e){
        var v=Vault(c);
        var source=Plain(Path.Combine(c.RootPath,e.Id));
        var dest=Path.Combine(v.RootPath,e.Id);
        if(v.IsRetired(e.Id,"") || IsAutoEntry(e))throw new IOException("归档位置不可用，已保留原存档。");
        void CopyTree(string from,string to,bool existing,int depth=0){
            if(depth>32)throw new IOException("归档子目录层级异常，已保留原存档。");
            foreach(var path in Directory.EnumerateFileSystemEntries(Plain(from))){
                var target=Path.Combine(to,Path.GetFileName(path));
                if(Directory.Exists(Plain(path))){
                    if(!existing)Directory.CreateDirectory(target);
                    CopyTree(path,Plain(target),existing,depth+1);
                }else{
                    if(!existing)File.Copy(path,target);
                    using var a=File.OpenRead(path);using var b=File.OpenRead(Plain(target));
                    if(!SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b)))throw new IOException("归档副本冲突，已保留原存档。");
                }
            }
        }
        if(Directory.Exists(dest))CopyTree(source,Plain(dest),true);
        else{
            var stage=Directory.CreateDirectory(Path.Combine(v.RootPath,".ending-"+Guid.NewGuid().ToString("N")));
            CopyTree(source,stage.FullName,false);
            Directory.Move(stage.FullName,dest);
        }
        var stored=v.Read(e.Id);
        if(Note(stored,Outcome.Open)!=Note(e,Outcome.Open))throw new IOException("归档副本已变化。");
        ValidateSnapshot(stored,v.ReadPayload(stored));
        RequireCurrent(c,e);
    }
    internal static IReadOnlyList<CatalogItem> CompletionEntries(RunCatalog c,SerializableRun run,bool solo,bool explicitEnd,string reason){
        if(!ManagedCompletion(solo,explicitEnd,reason))return c.Inspect();
        var items=InspectCatalog(c);
        // Complete creates a source-wide tombstone on an empty match. Fail closed if the
        // active revision changed while copying, and never let a second ID be retired.
        var e=Prop<RunEntry?>("SaveLibrary","ActiveEntry")??throw new IOException("当前对局已变化。");
        if(c.RootPath!=Catalog.RootPath || e.SourceKey!=(string)Call("RunStorage","Key",run)!)throw new IOException("对局来源已变化。");
        RequireCurrent(c,e);
        RequireNoPendingCleanup(c);
        if(Ambiguous(c,e,items))throw new IOException("存在同源分支，保留续玩存档。");
        var item=items.Single(i=>i.Id==e.Id && i.Entry!=null);
        if(Note(item.Entry!,Outcome.Open)!=Note(e,Outcome.Open))throw new IOException("存档已变化。");
        return [item];
    }
}
