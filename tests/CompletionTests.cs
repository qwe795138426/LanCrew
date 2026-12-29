using HarmonyLib;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Core;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

static partial class Tests
{
    static int retires,ended;
    static string CompletionPath(bool multiplayer){Check(multiplayer,"unexpected solo write");return WorkingPath;}
    static void CompletionEnded()=>ended++;
    static void TrackRetire(RunCatalog __instance){if(__instance.RootPath==Catalog.RootPath)retires++;}
    // Keep Complete, Matches, Retire and targeted RemoveWorking real. No engine paths or live session.
    static IEnumerable<CodeInstruction> CompletionPaths(IEnumerable<CodeInstruction> code){
        var library=Invoke<Type>("Mod","SaveLibrary");var storage=Invoke<Type>("Mod","RunStorage");int sites=0;
        foreach(var op in code){
            if(op.operand is MethodInfo m){
                if(m.DeclaringType==library && m.Name=="get_Catalog"){
                    op.operand=AccessTools.PropertyGetter(typeof(Tests),nameof(Catalog));sites++;
                }else if(m.DeclaringType==storage && m.Name=="PathFor"){
                    op.operand=AccessTools.Method(typeof(Tests),nameof(CompletionPath));sites++;
                }else if(m.DeclaringType==library && m.Name=="Ended"){
                    op.operand=AccessTools.Method(typeof(Tests),nameof(CompletionEnded));sites++;
                }
            }
            yield return op;
        }
        Check(sites==3,"unexpected completion boundaries");
    }
    static SerializableRun DecodeRun(RunEntry e)=>(SerializableRun)Invoke<object>("Call","SaveLibrary","Decode",new object[]{Catalog.ReadPayload(e),false});
    static void Complete(SerializableRun run,string reason="abandoned"){
        retires=ended=0;
        Invoke("Call","RunStorage","Complete",new object[]{run,false,true,reason});
    }
    static RunEntry Lost(RunCatalog root,bool abandoned=true){
        var win=Won(root);var data=JsonNode.Parse(Catalog.ReadPayload(win))!;
        data["win_time"]=0;data["run_time"]=80;data["current_act_index"]=0;data.AsObject().Remove("pre_finished_room");
        var map=data["map_point_history"]!.AsArray();map.RemoveAt(2);map.RemoveAt(1);
        var history=Path.Combine(HistoryPath,WinFile);var h=JsonNode.Parse(File.ReadAllText(history))!;
        h["win"]=false;h["was_abandoned"]=abandoned;h["map_point_history"]=map.DeepClone();
        h["map_point_history"]![0]!.AsArray().Add(map[0]![0]!.DeepClone());
        File.WriteAllText(history,h.ToJsonString());
        var e=ActiveEntry=Catalog.Commit(win with {Act=1},JsonSerializer.SerializeToUtf8Bytes(data));
        Check(SourceKey(Catalog.ReadPayload(e))==e.SourceKey,"invalid synthetic key");
        File.WriteAllBytes(WorkingPath,Catalog.ReadPayload(e));return e;
    }
    static readonly RunManager Manager=(RunManager)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RunManager));
    static RunManager CurrentManager()=>Manager;
    static void GameState(bool final,bool abandoned){
        AccessTools.PropertySetter(typeof(RunManager),"HasRunEnded").Invoke(Manager,[final]);
        AccessTools.PropertySetter(typeof(RunManager),"IsAbandoned").Invoke(Manager,[abandoned]);
    }
    static IEnumerable<CodeInstruction> ManagerBoundary(IEnumerable<CodeInstruction> code){
        foreach(var op in code){
            if(op.Calls(AccessTools.PropertyGetter(typeof(RunManager),"Instance")))op.operand=AccessTools.Method(typeof(Tests),nameof(CurrentManager));
            yield return op;
        }
    }
    static void CompletionTests(){
        var storage=Invoke<Type>("Mod","RunStorage");
        Hooks.Patch(AccessTools.Method(storage,"Complete"),transpiler:new HarmonyMethod(typeof(Tests),nameof(CompletionPaths)));
        Hooks.Patch(AccessTools.Method(typeof(RunCatalog),"Retire"),prefix:new HarmonyMethod(typeof(Tests),nameof(TrackRetire)));
        foreach(bool element in new[]{false,true})Test("raw catalog Inspect blocked before Retire, null "+(element?"slot":"Slots"),root=>{
            var e=Lost(root);var bad=Save(Catalog,3);ManifestAs(Catalog,bad with {Slots=element?[null!]:null!});
            var original=Tree(root.RootPath);
            retires=ended=0;
            try{Catalog.Inspect();throw new Exception("expected native Inspect failure");}
            catch(Exception error) when(element?error.GetBaseException() is NullReferenceException:error.GetBaseException() is ArgumentNullException){
                Check((error.GetBaseException().StackTrace!.Contains("RunCatalog.Inspect") || error.GetBaseException().StackTrace!.Contains("RunCatalog.<Inspect>"))&&retires==0&&ended==0,"did not fail at Inspect");
                Check(Tree(root.RootPath).SequenceEqual(original),"native failure mutated files");
                Console.WriteLine($"Inspect -> {error.GetBaseException().GetType().Name}, retire={retires}, ended={ended}, state={State(e)}, recover={RecoveryFor(e)!=null}, recent={Recent().Length}");
            }
        });
        Hooks.Patch(AccessTools.Method(PluginType,"GameEnded"),transpiler:new HarmonyMethod(typeof(Tests),nameof(ManagerBoundary)));
        InstallHostBoundary();
        Test("abandon request before deaths, interrupted exit, delayed final history and undo",root=>{
            var e=Lost(root);MixBroken(Catalog);var run=DecodeRun(e);
            var history=Path.Combine(HistoryPath,WinFile);File.Move(history,history+".pending");
            var original=Tree(root.RootPath);
            foreach(bool abandoned in new[]{false,true}){
                GameState(false,abandoned);Complete(run);
                Check(retires==0&&ended==0&&Tree(root.RootPath).SequenceEqual(original)&&RecoveryFor(e)?.Id==e.Id,"abandon request treated as final");
            }
            var failed=Invoke<Task>("CompleteExit",Task.FromException(new IOException()),Record("ExitMarker",Session,MarkerPath,e.Id,null));
            Fails<IOException>(()=>failed.GetAwaiter().GetResult());
            Check(RecoveryFor(e)?.Id==e.Id&&Recent().Single().Id==e.Id,"failed exit lost recovery");
            var task=WaitEnd(e);Check(!task.IsCompleted,"missing history did not wait");
            File.Move(history+".pending",history);Bom(history);
            Check(task.GetAwaiter().GetResult()&&State(e)=="Abandoned"&&RecoveryFor(e)==null&&Recent().Length==0,"late abandonment ignored");
            Change(e,"Open");Check(RecoveryFor(e)?.Id==e.Id,"undo abandoned");
        });
        Test("confirmed mixed Complete retires one ID and preserves the original in the vault",root=>{
            var e=Lost(root);var c=Catalog;var v=Vault(c);MixBroken(c);MixBroken(v);
            var saved=Tree(Path.Combine(c.RootPath,e.Id));
            var damaged=new[]{c,v}.SelectMany(db=>Items(db).Where(i=>i.Entry==null).Select(i=>Path.Combine(db.RootPath,i.Id))).ToDictionary(d=>d,Tree);
            GameState(true,true);Complete(DecodeRun(e));
            Check(retires==1&&ended==1&&c.IsRetired(e.Id,"")&&!File.Exists(WorkingPath)&&Import()==null,"native completion missing");
            Catalog=new(c.RootPath);Invoke("NewSession");
            Check(RecoveryFor(e)==null&&Recent().Length==0&&Browser().All(i=>i.Entry==null)&&WaitEnd(e).Result,"retired recovery");
            var copy=Vault(Catalog).Read(e.Id);var archive=Tree(Path.Combine(v.RootPath,copy.Id));
            Check(saved.All(archive.Contains)&&Rows(v,2)==1,"original revisions missing");
            var fork=Restore(Catalog,copy);
            Check(Recent().Single().Id==fork.Id&&fork.Id!=e.Id&&fork.PayloadHash==e.PayloadHash,"vault restore");
            Check(damaged.Count==6&&damaged.All(p=>Tree(p.Key).SequenceEqual(p.Value)),"damaged materials changed");
            Console.WriteLine($"mixed Complete retire={retires}, ended={ended}, bad={damaged.Count}, preserved={saved.Length}, restored=true");
        });
        Test("review13: confirmed Complete refuses unrelated recovered retirement materials without sweeping",root=>{
            var e=Lost(root);var c=Catalog;var run=DecodeRun(e);var other=Save(c,2);
            var folder=Path.Combine(c.RootPath,other.Id);var files=ByteTree(folder);c.Retire(other.Id,other.Revision,"deleted");PutTree(folder,files);
            File.WriteAllText(FileAt(c,other,"native-run.save"),"different recovered adventure");
            File.WriteAllText(Path.Combine(folder,"recovered-notes.txt"),"preserve later material");
            var before=ByteTree(folder);var retired=Path.Combine(c.RootPath,"retired",other.Id+".json");var record=File.ReadAllBytes(retired);
            GameState(true,true);Fails<IOException>(()=>Complete(run));
            ExactTree(folder,before,"Complete swept another retired run");Check(File.ReadAllBytes(retired).AsSpan().SequenceEqual(record),"Complete rewrote other tombstone");
            Check(retires==0&&ended==0&&c.ReadPayload(e).AsSpan().SequenceEqual(File.ReadAllBytes(WorkingPath)),"Complete removed working material after refusal");
            Console.WriteLine("RETIRE production=RunStorage.Complete confirmed=A recovered_B=present stopped_before_Retire=true B_payload/extra/tombstone=byte-equal");
        });
        foreach(var (reason,outcome) in new[]{("abandoned","Abandoned"),("victory","Victory"),("deleted-after-defeat","Defeat")})
        Test("real retirement write failure and reopen after reload "+reason,root=>{
            var e=reason=="victory"?Won(root):Lost(root,reason=="abandoned");var c=Catalog;
            File.WriteAllBytes(WorkingPath,c.ReadPayload(e));var run=DecodeRun(e);
            MixBroken(c);MixBroken(Vault(c));Change(e,"Open");
            var retired=Directory.CreateDirectory(Path.Combine(c.RootPath,"retired"));
            Directory.CreateDirectory(Path.Combine(retired.FullName,e.Id+".tmp"));
            GameState(true,reason=="abandoned");
            Fails<IOException>(()=>Complete(run,reason));
            Check(retires==1&&ended==0&&!c.IsRetired(e.Id,""),"retirement failure not reached");
            object?[] warning=[null,"存档清理待重试","本局已结束，存档清理未完成。请返回存档管理或重启重试。\nIO_ERROR"];
            Check(Invoke<bool>("EndingNotice",warning)&&((string)warning[2]!).EndsWith("已结束」找回本局。"),"cleanup error hidden or misleading");
            File.Delete(Path.Combine(HistoryPath,WinFile));
            Invoke("NewSession");Catalog=new(c.RootPath);ActiveEntry=Catalog.Read(e.Id);
            Check(State(e)==outcome&&NoticeShown("其他消息")&&WaitEnd(e).Result&&RecoveryFor(e)==null,"false recovery after "+reason);
            Check(Import()?.Id==e.Id&&Recent().Length==0&&Browser().All(i=>i.Entry==null)&&Rows(Catalog,4)==1&&Rows(Catalog,0)==0,"default candidate after failure");
            Change(e,"Open");Check(Recent().Single().Id==e.Id&&RecoveryFor(e)?.Id==e.Id&&Browser().Single(i=>i.Entry!=null).Id==e.Id,"archive undo");
            Console.WriteLine($"{reason} write failure retire={retires}, ended={ended}, reload={outcome}, recent=0, notice=false, undo=true");
        });
        Test("late save, lost trust and failed archive block retirement",root=>{
            var e=Lost(root);var c=Catalog;var run=DecodeRun(e);Change(e,"Open");GameState(true,true);
            Trusted=false;
            try{Complete(run);Check(retires==0&&RecoveryFor(e)?.Id==e.Id,"untrusted run retired");}
            finally{Trusted=true;}
            var updated=c.Commit(e,c.ReadPayload(e));Change(updated,"Open");Complete(run);
            Check(retires==0&&RecoveryFor(updated)?.Id==e.Id,"stale revision retired");
            ActiveEntry=updated;var vault=Vault(c);var occupied=Path.Combine(vault.RootPath,e.Id);
            Directory.CreateDirectory(occupied);File.WriteAllText(Path.Combine(occupied,"manifest.json"),"{");
            var before=Tree(occupied);Fails<IOException>(()=>Complete(run));
            Check(retires==0&&ended==0&&Tree(occupied).SequenceEqual(before)&&State(updated)=="Abandoned"&&RecoveryFor(updated)==null,"archive collision");
            Check(c.ReadPayload(updated).SequenceEqual(File.ReadAllBytes(WorkingPath)),"original removed on failure");
        });
        Test("abandon wrong history, same source fork, stale callback, bad retirement",root=>{
            var e=Lost(root);var c=Catalog;var run=DecodeRun(e);var history=Path.Combine(HistoryPath,WinFile);
            var raw=File.ReadAllText(history);
            foreach(Action<JsonNode> mutate in new Action<JsonNode>[]{h=>h["start_time"]=1,h=>h["win"]=true,h=>h["was_abandoned"]=false,h=>h["seed"]="other",h=>h["run_time"]=79,h=>h["players"]![1]!["id"]=3,h=>h["map_point_history"]![0]![0]!["map_point_type"]="other"}){
                var h=JsonNode.Parse(raw)!;mutate(h);File.WriteAllText(history,h.ToJsonString());Check(State(e)=="Open","wrong abandon history");
            }
            File.WriteAllText(history,raw);GameState(true,true);
            var other=ActiveEntry=Save(c,2);Complete(run);Check(retires==0&&!File.Exists(Invoke<string>("NotePath",c,other)),"stale callback");
            ActiveEntry=e;var id=Guid.NewGuid().ToString("N");var fork=c.Commit(e with {Id=id,SourceKey="crew:"+id+":"+e.SourceKey},c.ReadPayload(e));
            // Shared history and an ActiveEntry alone do not identify a host selection.
            Check(ResumeEntry==null&&HostedService==null,"unexpected live selection");
            var original=Tree(root.RootPath);Complete(run);
            Check(retires==0&&ended==0&&Recent().Length==3&&RecoveryFor(e)?.Id==e.Id&&Tree(root.RootPath).SequenceEqual(original),"unselected original changed");
            ManifestAs(c,fork with {Slots=[null!]});Complete(run);Check(retires==0&&State(e)=="Open","damaged fork");
            var folder=Directory.CreateDirectory(Path.Combine(c.RootPath,"retired"));File.WriteAllText(Path.Combine(folder.FullName,id+".json"),"{");
            original=Tree(root.RootPath);Fails<JsonException>(()=>Complete(run));Fails<JsonException>(()=>Recent());
            Check(retires==0&&Tree(root.RootPath).SequenceEqual(original),"bad retirement ignored");
        });
    }
}
