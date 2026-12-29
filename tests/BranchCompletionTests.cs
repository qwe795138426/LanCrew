using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using System.Reflection.Emit;
using Sts2LanCoop.Core;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json.Nodes;

static partial class Tests
{
    static RunEntry? ResumeEntry {get;set;}
    static INetHostGameService? HostedService {get;set;}
    static void EnterBranch(RunEntry e){
        Invoke("NewSession");
        HostedService=DispatchProxy.Create<INetHostGameService,InertHost>();
        Invoke("Watch",HostedService);
        AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(Manager,[HostedService]);
        ActiveEntry=ResumeEntry=e;
        File.WriteAllText(MarkerPath,e.Id);
    }
    static RunEntry Fork(RunCatalog root,string layout,string reason,bool original=false){
        var parent=reason=="victory"?Won(root):Lost(root,reason=="abandoned");
        var c=Catalog;var v=Vault(c);var data=c.ReadPayload(parent);
        Backup(c,parent);var backup=v.Read(parent.Revision);Invoke("Toggle",v,backup);
        RunEntry branch;
        if(layout=="rewind"){
            var newer=c.Commit(parent with {Floor=parent.Floor+1},data);
            branch=Invoke<RunEntry>("Branch",c,newer,parent.Revision);
        }else{
            if(layout=="only")Directory.Move(Path.Combine(c.RootPath,parent.Id),Path.Combine(root.RootPath,"original"));
            branch=Restore(c,backup);
        }
        if(layout!="only"){
            Restore(c,backup);Save(c,8);
        }
        var selected=original?c.Read(parent.Id):branch;
        EnterBranch(selected);
        var doc=JsonNode.Parse(data)!;doc["save_time"]=321;
        File.WriteAllText(WorkingPath,doc.ToJsonString());
        var saved=ActiveEntry=c.Commit(selected with {SourceKey=parent.SourceKey,Floor=9},File.ReadAllBytes(WorkingPath));
        var expected=original?parent.SourceKey:"crew:"+branch.Id+":"+parent.SourceKey;
        Check(saved.Id==selected.Id&&saved.SourceKey==expected&&saved.Revision!=selected.Revision&&saved.PayloadHash!=selected.PayloadHash,"save lost identity");
        GameState(true,reason=="abandoned");Manager.WinTime=reason=="victory"?90:0;
        return saved;
    }
    static Task? branchWrite;
    static Action? onBranchWriteCheck;
    static Task? PendingBranchWrite(){
        Interlocked.Exchange(ref onBranchWriteCheck,null)?.Invoke();
        return branchWrite;
    }
    static IEnumerable<CodeInstruction> BranchBoundary(IEnumerable<CodeInstruction> code){
        foreach(var op in ManagerBoundary(code)){
            if(op.Calls(AccessTools.PropertyGetter(typeof(SaveManager),"Instance")))continue;
            if(op.Calls(AccessTools.PropertyGetter(typeof(SaveManager),"CurrentRunSaveTask"))){
                op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(PendingBranchWrite));
            }
            yield return op;
        }
    }
    static void InstallHostBoundary(){
        Hooks.Patch(AccessTools.Method(PluginType,"BranchHost"),transpiler:new HarmonyMethod(typeof(Tests),nameof(BranchBoundary)));
        var properties=Field<ConcurrentDictionary<(string,string),PropertyInfo>>("properties");
        foreach(var name in new[]{"ResumeEntry","HostedService"})properties[("LanSession",name)]=AccessTools.Property(typeof(Tests),name);
    }
    static void BranchCompletionTests(){
        foreach(var layout in new[]{"only","restore","rewind"})
        foreach(var (reason,outcome) in new[]{("victory","Victory"),("abandoned","Abandoned"),("deleted-after-defeat","Defeat")})
        Test($"branch {layout} {reason} reload",root=>{
            var e=Fork(root,layout,reason);var c=Catalog;
            if(layout!="only"){MixBroken(c);MixBroken(Vault(c));}
            var before=Tree(root.RootPath);
            Check(State(e)=="Open"&&RecoveryFor(e)?.Id==e.Id,"shared history inferred branch ending");
            var others=Recent().Where(r=>r.Id!=e.Id).Select(r=>r.Id).Order().ToArray();
            Check(others.Length==(layout=="only"?0:3),"fixture scope");
            Complete(DecodeRun(e),reason);
            Check(retires==0&&ended==0&&!c.IsRetired(e.Id,"")&&File.Exists(WorkingPath),"branch triggered native retirement");
            Invoke("NewSession");Catalog=new(c.RootPath);ActiveEntry=e=Catalog.Read(e.Id);
            var state=State(e);var recovery=RecoveryFor(e)!=null;var listed=Recent().Any(r=>r.Id==e.Id);var browser=Browser().Any(i=>i.Id==e.Id);
            Console.WriteLine($"branch {layout} {reason} state={state} recovery={recovery} recent={listed} browser={browser} retired={retires}");
            Check(state==outcome&&!recovery&&!listed&&!browser,"ended branch returned after reload");
            File.Move(Path.Combine(HistoryPath,WinFile),Path.Combine(HistoryPath,WinFile+".late"));
            Check(WaitEnd(e).Result&&NoticeShown("其他消息")&&Rows(Catalog,4)==1&&Import()?.Id==e.Id,"notice or import");
            Check(Recent().Select(r=>r.Id).Order().SequenceEqual(others)&&Browser().Where(i=>i.Entry!=null).Select(i=>i.Id).Order().SequenceEqual(others),"siblings changed");
            Change(e,"Open");Check(State(e)=="Open"&&RecoveryFor(e)?.Id==e.Id&&Recent().Any(r=>r.Id==e.Id)&&Browser().Any(i=>i.Id==e.Id),"manual reopen failed");
            File.Move(Path.Combine(HistoryPath,WinFile+".late"),Path.Combine(HistoryPath,WinFile));
            var after=Tree(root.RootPath);Check(after.Length==before.Length+1&&before.All(after.Contains),"changed original, sibling, favorite or damaged materials");
        });
        Test("branch refuses wrong host, callback, source, save, revision and unconfirmed abandon",root=>{
            var e=Fork(root,"restore","abandoned");var c=Catalog;var run=DecodeRun(e);
            var selected=ResumeEntry;var host=HostedService;
            void Reject(SerializableRun? other=null,string reason="abandoned"){
                var original=Tree(root.RootPath);Complete(other??run,reason);
                Check(retires==0&&ended==0&&Tree(root.RootPath).SequenceEqual(original)&&State(e)=="Open","unsafe completion");
            }
            GameState(false,true);Reject();GameState(true,false);Reject();Reject(null,"victory");GameState(true,true);
            Active=false;Reject();Active=true;Trusted=false;Reject();Trusted=true;
            branchWrite=new TaskCompletionSource().Task;Reject();branchWrite=null;
            HostedService=null;Reject();HostedService=host;
            ResumeEntry=Recent().First(r=>r.Id!=e.Id&&r.SourceKey.StartsWith("crew:"));Reject();ResumeEntry=selected;
            Reject(DecodeRun(Recent().First(r=>r.Name=="Test")));
            ActiveEntry=e with {Owner=77};Reject();ActiveEntry=e with {SourceKey=selected!.SourceKey+"0"};Reject();ActiveEntry=e;
            var updated=c.Commit(e,c.ReadPayload(e));Reject();ActiveEntry=e=updated;
            var bad=e with {SourceKey="crew:"+Guid.NewGuid().ToString("N")+":"+SourceKey(c.ReadPayload(e))};
            ManifestAs(c,bad);ActiveEntry=ResumeEntry=bad;Reject();ManifestAs(c,e);ActiveEntry=e;ResumeEntry=selected;
            Check(RecoveryFor(e)?.Id==e.Id,"interrupted branch no longer recoverable");
        });
        Test("branch note IO failure and corrupt retirement leave entire branch intact",root=>{
            var e=Fork(root,"rewind","deleted-after-defeat");var run=DecodeRun(e);var c=Catalog;
            Directory.CreateDirectory(Invoke<string>("NotePath",c,e));var before=Tree(root.RootPath);
            Fails<IOException>(()=>Complete(run,"deleted-after-defeat"));
            Check(Tree(root.RootPath).SequenceEqual(before)&&RecoveryFor(e)?.Id==e.Id&&retires==0,"write failure");
            var dir=Directory.CreateDirectory(Path.Combine(c.RootPath,"retired"));File.WriteAllText(Path.Combine(dir.FullName,Guid.NewGuid().ToString("N")+".json"),"{");
            before=Tree(root.RootPath);Fails<System.Text.Json.JsonException>(()=>Complete(run,"deleted-after-defeat"));
            Check(Tree(root.RootPath).SequenceEqual(before)&&retires==0,"corrupt retirement bypassed");
        });
        Test("guarded branch victory requires active service and matching full history",root=>{
            var e=Fork(root,"rewind","victory");var c=Catalog;var history=Path.Combine(HistoryPath,WinFile);
            var data=File.ReadAllText(history);var wrong=JsonNode.Parse(data)!;wrong["seed"]="other";
            bool Confirm()=>Invoke<bool>("ConfirmBranchVictory",c,e,HistoryPath);
            File.WriteAllText(history,wrong.ToJsonString());Check(!Confirm(),"wrong history");
            File.WriteAllText(history,data);Manager.WinTime=91;Check(!Confirm(),"wrong live result");Manager.WinTime=90;
            GameState(false,false);Check(!Confirm(),"not final");GameState(true,false);
            GuardedVictory(e);Check(guardedNotices==0,"guarded branch notice");
            Check(State(e)=="Victory"&&Rows(c,4)==1&&RecoveryFor(e)==null,"guarded victory");
            Change(e,"Open");Check(State(e)=="Open"&&RecoveryFor(e)?.Id==e.Id,"undo");
        });
        Test("guarded victory rechecks subscription after live branch validation",root=>{
            var e=Fork(root,"restore","victory",true);var before=Tree(root.RootPath);
            // The history worker has returned. Rebind the same service during the host check,
            // before FinalHistory reads the matching file. Neither ID nor revision changes.
            bool rebound=false;
            onBranchWriteCheck=()=>{Invoke("Watch",HostedService);rebound=true;};
            try{GuardedVictory(e);}finally{onBranchWriteCheck=null;}
            Console.WriteLine($"guarded branch rebound={rebound} staleState={State(e)} notices={guardedNotices}");
            Check(rebound && State(e)=="Open" && before.SequenceEqual(Tree(root.RootPath)) && guardedNotices==0,"retired subscription wrote a branch result");
            GuardedVictory(e);
            Check(State(e)=="Victory" && Rows(Catalog,4)==1 && guardedNotices==0 && retires==0 && ended==0,"current subscription lost valid victory");
        });
        Test("delayed guarded branch history is session and revision scoped",root=>{
            var e=Fork(root,"only","victory");var c=Catalog;var path=Path.Combine(HistoryPath,WinFile);
            Task<bool> Start(){File.Move(path,path+".pending");var task=Invoke<Task<bool>>("WaitForResult",c,e,Session,true);Check(!task.IsCompleted,"no wait");return task;}
            void Finish(Task<bool> task,string state){File.Move(path+".pending",path);Check(task.GetAwaiter().GetResult()&&State(e)==state,"late history crossed session/revision");}
            var wait=Start();Invoke("NewSession");Finish(wait,"Open");
            wait=Start();Invoke("Watch",HostedService);Finish(wait,"Open");
            wait=Start();ActiveEntry=e=c.Commit(e,c.ReadPayload(e));Finish(wait,"Open");
            wait=Start();Finish(wait,"Victory");
            ActiveEntry=e=c.Commit(e,c.ReadPayload(e));Check(State(e)=="Open"&&RecoveryFor(e)?.Id==e.Id,"old note applied to new revision");
        });
        Test("missing guarded victory history keeps prompt, manual archive and undo",root=>{
            var e=Fork(root,"only","victory");var c=Catalog;
            File.Delete(Path.Combine(HistoryPath,WinFile));
            Check(!Invoke<Task<bool>>("WaitForResult",c,e,Session,true).GetAwaiter().GetResult(),"unverified prompt suppressed");
            Check(RecoveryFor(e)?.Id==e.Id&&Recent().Single().Id==e.Id,"uncertain branch not recoverable");
            Change(e,"Manual");Check(RecoveryFor(e)==null&&Recent().Length==0,"manual archive");
            Change(e,"Open");Check(RecoveryFor(e)?.Id==e.Id&&Recent().Single().Id==e.Id,"manual undo");
        });
    }
}
