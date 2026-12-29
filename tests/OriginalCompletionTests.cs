using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Core;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json.Nodes;

static partial class Tests
{
    // Exercise the pinned LAN postfix and its real HasUnresolvedEnding check. Supply a second
    // Harmony owner without running OnEnded. Keep Godot and network calls out of the process.
    static int guardedWarnings,guardedNotices;
    static void ExtraEndingPatch(){}
    static void GuardedWarning(string text){Check(text.Contains("最终结局尚无法确认"),"unexpected warning");guardedWarnings++;}
    static int guardThread,inlineScans,workerScans;
    static void ObserveGuardScan(){
        if(Environment.CurrentManagedThreadId==guardThread)inlineScans++;else workerScans++;
    }
    static IEnumerable<CodeInstruction> CountGuardScans(IEnumerable<CodeInstruction> code){
        var inspect=AccessTools.Method(PluginType,"InspectCatalog");
        foreach(var op in code){
            if(op.Calls(inspect))yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(Tests),nameof(ObserveGuardScan))).MoveLabelsFrom(op);
            yield return op;
        }
    }
    static Task? guardedTask;
    static string? guardedText;
    static void GuardedNotice(object? parent,string title,string text){
        if(Invoke<bool>("EndingNotice",parent,title,text)){guardedNotices++;guardedText=text;}
    }
    static IEnumerable<CodeInstruction> GuardedBoundaries(IEnumerable<CodeInstruction> code){
        foreach(var op in code){
            if(op.operand is MethodInfo m){
                switch(m.DeclaringType?.Name+"."+m.Name){
                    case "LanSession.get_Active": case "LanSession.get_HostedService":
                        op.operand=AccessTools.PropertyGetter(typeof(Tests),m.Name[4..]);break;
                    case "GD.PushWarning":op.operand=AccessTools.Method(typeof(Tests),nameof(GuardedWarning));break;
                    case "Engine.GetMainLoop":op.opcode=OpCodes.Ldnull;op.operand=null;break;
                    case "SceneTree.get_Root":op.opcode=OpCodes.Nop;op.operand=null;break;
                    case "NativeUi.Notice":op.operand=AccessTools.Method(typeof(Tests),nameof(GuardedNotice));break;
                    case "Plugin.GuardedVictory":
                        yield return op;yield return new(OpCodes.Dup);
                        yield return new(OpCodes.Stsfld,AccessTools.Field(typeof(Tests),nameof(guardedTask)));continue;
                }
            }
            yield return op;
        }
    }
    static void GuardedVictory(RunEntry e,Action? duringScan=null,bool solo=false){
        var onEnded=AccessTools.Method(typeof(RunManager),"OnEnded");
        var postfix=AccessTools.Method(Invoke<Type>("Mod","RetireFinishedRun"),"Postfix");
        var show=AccessTools.Method(PluginType,"ShowUnconfirmed");
        // The optimizer can inline the empty CatalogScan constructor. Instrument the
        // actual catalog call inside the file worker instead, with both JIT policies.
        var inspect=PluginType.GetNestedTypes(BindingFlags.NonPublic|BindingFlags.Public)
            .SelectMany(t=>t.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static|BindingFlags.DeclaredOnly))
            .Single(m=>m.Name.StartsWith("<WaitForResult>b__",StringComparison.Ordinal) &&
                PatchProcessor.GetOriginalInstructions(m).Any(op=>op.Calls(AccessTools.Method(PluginType,"InspectCatalog"))));
        Hooks.Patch(inspect,transpiler:new HarmonyMethod(typeof(Tests),nameof(CountGuardScans)));
        Hooks.Patch(onEnded,postfix:new HarmonyMethod(typeof(Tests),nameof(ExtraEndingPatch)));
        Hooks.Patch(postfix,transpiler:new HarmonyMethod(typeof(Tests),nameof(GuardedBoundaries)));
        Hooks.Patch(show,transpiler:new HarmonyMethod(typeof(Tests),nameof(GuardedBoundaries)));
        try{
            Check(Invoke<bool>("Call","RunStorage","HasUnresolvedEnding",Array.Empty<object>()),"expected upstream guard");
            guardThread=Environment.CurrentManagedThreadId;inlineScans=workerScans=0;
            guardedWarnings=guardedNotices=retires=ended=0;guardedText=null;guardedTask=null;
            var run=DecodeRun(e);if(solo)run.Players.RemoveAt(1);
            void Fire()=>postfix.Invoke(null,[Manager,true,true,true,run]);
            var gate=Field<SemaphoreSlim>("historyScan");Check(gate.Wait(2000),"history worker gate");
            Task first;
            try{
                Fire();
                Console.WriteLine($"guarded initial warnings={guardedWarnings} notices={guardedNotices}");
                if(solo){Check(guardedTask==null && guardedNotices==0 && inlineScans==0 && workerScans==0,"single player entered ending review");return;}
                Check(guardedWarnings==0&&guardedNotices==0,"guard emitted warning or notice before verification");
                first=guardedTask!;Check(first!=null && !first.IsCompleted,"wrong scan boundary");
                Fire();Check(guardedTask!.IsCompleted,"duplicate verification queued");
                duringScan?.Invoke();
            }finally{gate.Release();}
            first!.GetAwaiter().GetResult();
            Console.WriteLine($"guarded final warnings={guardedWarnings} notices={guardedNotices} retired={retires} ended={ended} inlineScans={inlineScans} workerScans={workerScans}");
            Check(inlineScans==0,"catalog scanned on callback thread");
        }finally{
            Hooks.Unpatch(inspect,HarmonyPatchType.All,Hooks.Id);
            Hooks.Unpatch(show,HarmonyPatchType.All,Hooks.Id);
            Hooks.Unpatch(postfix,HarmonyPatchType.All,Hooks.Id);
            Hooks.Unpatch(onEnded,HarmonyPatchType.All,Hooks.Id);
        }
    }
    static void OriginalCompletionTests(){
        Test("guarded standard victory is silent before and after verification",root=>{
            var e=Won(root);EnterBranch(e);GameState(true,false);Manager.WinTime=90;
            Check(State(e)=="Victory","fixture history not confirmed");
            var before=Tree(root.RootPath);GuardedVictory(e);
            Check(workerScans==1&&guardedWarnings==0&&guardedNotices==0&&retires==0&&ended==0&&before.SequenceEqual(Tree(root.RootPath)),"guarded standard victory changed files or warned");
        });
        foreach(var mode in new[]{"late","unknown","reconnect","session","revision","solo"})
        Test("guarded standard victory "+mode,root=>{
            var e=Won(root);EnterBranch(e);GameState(true,false);Manager.WinTime=90;
            var history=Path.Combine(HistoryPath,WinFile);var raw=File.ReadAllBytes(history);
            File.Delete(history);var before=Tree(root.RootPath);
            GuardedVictory(e,()=>{
                if(mode=="late")File.WriteAllBytes(history,raw);
                if(mode=="reconnect")Invoke("Watch",HostedService);
                if(mode=="session")Invoke("NewSession");
                if(mode=="revision")ActiveEntry=Catalog.Commit(e,Catalog.ReadPayload(e));
            },mode=="solo");
            Check(guardedWarnings==0&&retires==0&&ended==0&&guardedNotices==(mode=="unknown"?1:0),"wrong final warning count");
            if(mode=="late")Check(State(e)=="Victory","late evidence lost");
            if(mode is "unknown" or "solo"){
                Check(workerScans==(mode=="solo"?0:7),"unexpected review attempts");
                Check(mode=="solo"?guardedText==null:guardedText!=null&&!guardedText.Contains("删除")&&guardedText.Contains("标记已结束"),"unsafe guidance");
                Check(before.SequenceEqual(Tree(root.RootPath))&&RecoveryFor(e)?.Id==e.Id,"unknown modified archive");
            }
        });
        foreach(var (layout,reason,outcome) in new[]{("restore","victory","Victory"),("rewind","abandoned","Abandoned"),
            ("restore","deleted-after-defeat","Defeat"),("rewind","guarded","Victory")})
        Test($"original {layout} {reason} reload and undo",root=>{
            var e=Fork(root,layout,reason=="guarded"?"victory":reason,true);var c=Catalog;
            Check(e.SourceKey.Length==64&&ResumeEntry!.Id==e.Id&&ResumeEntry.Revision!=e.Revision,"original was not resumed and saved");
            var siblings=Recent().Where(r=>r.Id!=e.Id).Select(r=>r.Id).Order().ToArray();
            Check(siblings.Length==3&&Recent().Count(r=>r.SourceKey=="crew:"+r.Id+":"+e.SourceKey)==2,"missing siblings");
            var before=Tree(root.RootPath);
            Check(State(e)=="Open"&&RecoveryFor(e)?.Id==e.Id,"shared history identified original");
            if(reason=="guarded")GuardedVictory(e);else Complete(DecodeRun(e),reason);
            Invoke("NewSession");Catalog=new(c.RootPath);ActiveEntry=e=Catalog.Read(e.Id);
            var after=Tree(root.RootPath);var state=State(e);var recovery=RecoveryFor(e)!=null;
            Console.WriteLine($"original {layout} {reason} state={state} recovery={recovery} retired={retires} ended={ended} added={after.Length-before.Length}");
            Check(retires==0&&ended==0&&!Catalog.IsRetired(e.Id,e.SourceKey)&&after.Length==before.Length+1&&before.All(after.Contains)
                &&File.Exists(Invoke<string>("NotePath",Catalog,e)),"unexpected change to original, favorite, siblings or working save");
            Check(state==outcome&&!recovery&&Rows(Catalog,4)==1&&WaitEnd(e).Result&&Import()?.Id==e.Id,"ending not isolated");
            Check(Recent().Select(r=>r.Id).Order().SequenceEqual(siblings)&&Browser().Select(i=>i.Id).Order().SequenceEqual(siblings),"other runs changed");
            foreach(var id in siblings){var other=Catalog.Read(id);Invoke("ValidateSnapshot",other,Catalog.ReadPayload(other));}
            File.Delete(Path.Combine(HistoryPath,WinFile));Check(State(e)==outcome&&WaitEnd(e).Result,"history required after note");
            Change(e,"Open");Catalog=new(c.RootPath);e=Catalog.Read(e.Id);
            Check(State(e)=="Open"&&RecoveryFor(e)?.Id==e.Id&&Recent().Length==4&&Browser().Count==4,"original undo");
            var updated=ActiveEntry=Catalog.Commit(e,Catalog.ReadPayload(e));
            Check(updated.Revision!=e.Revision&&State(updated)=="Open","next save rejected after undo");
        });
        Test("original requires live host, selection, trust, snapshot and terminal evidence",root=>{
            var e=Fork(root,"restore","victory",true);var c=Catalog;var run=DecodeRun(e);
            var host=HostedService;var selected=ResumeEntry!;
            var sibling=Recent().First(r=>r.SourceKey.StartsWith("crew:"));
            void Reject(){
                var before=Tree(root.RootPath);
                Complete(run,"victory");
                Check(!Invoke<bool>("ConfirmBranchVictory",c,e,HistoryPath),"guarded result accepted");
                Check(retires==0&&ended==0&&before.SequenceEqual(Tree(root.RootPath))&&State(e)=="Open","invalid evidence changed catalog");
            }
            Active=false;Reject();Active=true;
            HostedService=DispatchProxy.Create<INetHostGameService,InertHost>();Reject();HostedService=host;
            var net=AccessTools.PropertySetter(typeof(RunManager),"NetService");
            net.Invoke(Manager,[null]);Reject();net.Invoke(Manager,[host]);
            ResumeEntry=null;Reject();ResumeEntry=sibling;Reject();ResumeEntry=selected with {Id=sibling.Id};Reject();
            ResumeEntry=selected with {Owner=77};Reject();ResumeEntry=selected with {SourceKey=sibling.SourceKey};Reject();ResumeEntry=selected;
            ActiveEntry=selected;Reject();ActiveEntry=e with {PayloadHash=selected.PayloadHash};Reject();ActiveEntry=e;
            Trusted=false;Reject();Trusted=true;branchWrite=new TaskCompletionSource().Task;Reject();branchWrite=null;
            GameState(false,false);Reject();GameState(true,true);Reject();GameState(true,false);Manager.WinTime=89;Reject();Manager.WinTime=90;
            var before=Tree(root.RootPath);Complete(DecodeRun(Recent().Single(r=>r.Name=="Test")),"victory");
            Check(retires==0&&ended==0&&before.SequenceEqual(Tree(root.RootPath)),"wrong callback key");
            var stale=DecodeRun(e);stale.WinTime=89;Complete(stale,"victory");
            Check(retires==0&&ended==0&&before.SequenceEqual(Tree(root.RootPath)),"wrong callback time");
            var path=Path.Combine(HistoryPath,WinFile);var h=JsonNode.Parse(File.ReadAllText(path))!;h["seed"]="OTHER";
            File.WriteAllText(path,h.ToJsonString());before=Tree(root.RootPath);
            Check(!Invoke<bool>("ConfirmBranchVictory",c,e,HistoryPath)&&before.SequenceEqual(Tree(root.RootPath)),"unrelated history accepted");
            ManifestAs(c,e with {Slots=[new(){NativeId=1},new(){NativeId=99}]});before=Tree(root.RootPath);
            Fails<IOException>(()=>Complete(run,"victory"));Check(retires==0&&ended==0&&before.SequenceEqual(Tree(root.RootPath)),"bad snapshot changed catalog");
        });
        Test("original delayed victory rejects stale session, subscription or revision and offline history",root=>{
            var e=Fork(root,"rewind","victory",true);var c=Catalog;var history=Path.Combine(HistoryPath,WinFile);
            retires=ended=0;
            void Reject(Action invalidate){
                File.Move(history,history+".pending");
                var gate=Field<SemaphoreSlim>("historyScan");Check(gate.Wait(2000),"delayed history gate");
                Task<bool> wait;string[] before;
                try{
                    wait=Invoke<Task<bool>>("WaitForResult",c,e,Session,true);
                    Check(!wait.IsCompleted,"no wait for history");invalidate();File.Move(history+".pending",history);
                    before=Tree(root.RootPath);
                }finally{gate.Release();}
                Check(wait.GetAwaiter().GetResult(),"stale callback requested a prompt");
                Check(State(e)=="Open","stale callback changed original outcome");
                Check(before.SequenceEqual(Tree(root.RootPath)),"stale callback wrote to disk");
            }
            Reject(()=>Invoke("NewSession"));Reject(()=>Invoke("Watch",HostedService));Reject(()=>ActiveEntry=e=c.Commit(e,c.ReadPayload(e)));
            var original=Tree(root.RootPath);
            Check(!WaitEnd(e).Result&&RecoveryFor(e)?.Id==e.Id&&original.SequenceEqual(Tree(root.RootPath))&&retires==0&&ended==0,"offline history inferred outcome");
            File.Move(history,history+".pending");var valid=Invoke<Task<bool>>("WaitForResult",c,e,Session,true);
            Check(!valid.IsCompleted,"no wait for current result");File.Move(history+".pending",history);
            Check(valid.GetAwaiter().GetResult()&&State(e)=="Victory","current late history missed");
            ActiveEntry=e=c.Commit(e,c.ReadPayload(e));
            Check(State(e)=="Open"&&RecoveryFor(e)?.Id==e.Id,"old victory applied to new revision");
        });
    }
}
