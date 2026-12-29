using HarmonyLib;
using Sts2LanCoop.Core;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

static partial class Tests
{
    static long Session=> (long)AccessTools.Field(PluginType,"session").GetValue(null)!;
    static string HistoryPath=>Path.Combine(Path.GetDirectoryName(WorkingPath)!,"history");
    static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    static RunCatalog Scoped(RunCatalog root){
        string saves=Path.Combine(root.RootPath,"saves");WorkingPath=Path.Combine(saves,"current_run_mp.save");
        Directory.CreateDirectory(HistoryPath);
        return Catalog=new RunCatalog(Directory.CreateDirectory(Path.Combine(root.RootPath,Hash(saves)[..16])).FullName);
    }
    static IReadOnlyList<CatalogItem> Items(RunCatalog c)=>Invoke<IReadOnlyList<CatalogItem>>("InspectCatalog",c);
    static string State(RunEntry e)=>Invoke<object>("StatusOf",Catalog,e,Invoke<string?>("HistoryDirectory",Catalog),Items(Catalog)).ToString()!;
    static void Change(RunEntry e,string outcome)=>Invoke("SetOutcome",Catalog,e,Enum.Parse(AccessTools.Inner(PluginType,"Outcome"),outcome));
    static RunEntry[] Recent()=>Invoke<RunEntry[]>("Candidates",Catalog,Settings.PlayerId,Invoke<string?>("HistoryDirectory",Catalog));
    static IReadOnlyList<CatalogItem> Browser()=>Invoke<IReadOnlyList<CatalogItem>>("BrowserEntries",Catalog);
    static Task<bool> WaitEnd(RunEntry e)=>Invoke<Task<bool>>("WaitForEnding",Catalog,e,Session);
    static bool NoticeShown(string title)=>Invoke<bool>("EndingNotice",null,title,"有模组修改了结束流程");
    static string MarkerPath=>Invoke<string>("Marker",Catalog);
    static readonly string WinFile="1234.run";
    static RunEntry Won(RunCatalog root){
        var c=Scoped(root);
        var point=new {map_point_type="boss",rooms=new[]{new{model_id="ENCOUNTER.BOSS",room_type="boss"}}};
        var map=new[]{new[]{point},new[]{point},new[]{point}};
        string[] acts=["ACT.A","ACT.B","ACT.C"];
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new{start_time=1234,win_time=90,run_time=90,ascension=0,game_mode="standard",platform_type="none",is_custom_game=false,
            current_act_index=2,pre_finished_room=new{room_type="boss",is_pre_finished=true,encounter_id="ENCOUNTER.BOSS"},
            rng=new{seed="TEST"},players=new[]{new{net_id=1,character_id="CHARACTER.A"},new{net_id=2,character_id="CHARACTER.B"}},acts=acts.Select(id=>new{id}),map_point_history=map});
        var history=new{start_time=1234,win=true,was_abandoned=false,run_time=90,ascension=0,build_id="v0.115.0",game_mode="standard",platform_type="none",is_custom_game=false,
            seed="TEST",players=new[]{new{id=1,character="CHARACTER.A"},new{id=2,character="CHARACTER.B"}},acts,map_point_history=map};
        File.WriteAllBytes(Path.Combine(HistoryPath,WinFile),JsonSerializer.SerializeToUtf8Bytes(history));
        var e=c.Commit(new RunEntry{Owner=42,Name="fixture",Act=3,Floor=1,PlayerCount=2,GameVersion="v0.115.0",ModEnvironment=ModSyncRules.Digest("[]"u8.ToArray()),Slots=[new(){NativeId=1},new(){NativeId=2}],
            SourceKey=Hash("1234|TEST|Standard|None|1:CHARACTER.A;2:CHARACTER.B")},bytes);
        File.WriteAllText(MarkerPath,e.Id);ActiveEntry=e;
        return e;
    }
    static void EndingTests(){
        Test("native notice and defeat direct calls",_=>{
            var type=Invoke<Type>("Mod","RunEndFlow");
            Check(PatchProcessor.GetOriginalInstructions(AccessTools.Method(type,"Choose")).Any(op=>op.Calls(AccessTools.Method(PluginType,"DefeatStart"))),"missing defeat guard");
            Check(PatchProcessor.GetOriginalInstructions(AccessTools.Method(Invoke<Type>("Mod","NativeUi"),"Notice")).Any(op=>op.Calls(AccessTools.Method(PluginType,"EndingNotice"))),"missing notice guard");
        });
        Test("victory, defaults, manual reopen and isolated archive",root=>{
            var e=Won(root);var other=Save(Catalog);
            Check(State(e)=="Victory"&&WaitEnd(e).Result&&NoticeShown("其他消息"),"notice");
            Check(Recent().Single().Id==other.Id&&Browser().Single().Id==other.Id,"default entries");
            Change(e,"Open");Check(Recent().Length==2&&Browser().Count==2,"reopen");
            Change(e,"Manual");Check(State(e)=="Manual"&&State(other)=="Open","manual scope");
            Change(e,"Open");Check(State(e)=="Open"&&File.ReadAllText(MarkerPath)==e.Id,"undo");
            Fails<IOException>(()=>Change(e with {Owner=55},"Manual"));
            var updated=Catalog.Commit(e,Catalog.ReadPayload(e));
            Check(State(updated)=="Victory","stale override reached new revision");
            Fails<IOException>(()=>Change(e,"Manual"));
        });
        Test("wrong run, conflicting identity, nonterminal or broken history",root=>{
            var e=Won(root);string file=Path.Combine(HistoryPath,WinFile);var raw=File.ReadAllText(file);
            foreach(Action<JsonNode> mutate in new Action<JsonNode>[]{h=>h["win"]=false,h=>h["was_abandoned"]=true,h=>h["start_time"]=444,
                h=>h["run_time"]=99,h=>h["seed"]="OTHER",h=>h["build_id"]="other",h=>h["players"]![1]!["id"]=7,
                h=>h["players"]![0]!["character"]="OTHER",h=>h["acts"]![1]="OTHER",h=>h["map_point_history"]![0]![0]!["map_point_type"]="event",
                h=>h["map_point_history"]![2]![0]!["rooms"]![0]!["model_id"]="other",h=>h["platform_type"]="steam",h=>h["is_custom_game"]=true}){
                var doc=JsonNode.Parse(raw)!;mutate(doc);File.WriteAllText(file,doc.ToJsonString());
                Check(State(e)=="Open"&&Recent().Length==1,"misclassified history");
            }
            File.WriteAllText(file,"{");Check(State(e)=="Open","truncated history");
            File.WriteAllText(file,raw);Bom(file);Check(State(e)=="Victory","history BOM");
            var id=Guid.NewGuid().ToString("N");var fork=Catalog.Commit(e with {Id=id,SourceKey="crew:"+id+":"+e.SourceKey},Catalog.ReadPayload(e));
            Check(State(e)=="Open"&&State(fork)=="Open"&&Recent().Length==2,"same seed fork hidden");
            Change(e,"Manual");Check(Recent().Single().Id==fork.Id,"fork affected");
            var other=new RunCatalog(Path.Combine(root.RootPath,"other"));
            Check(Invoke<string?>("HistoryDirectory",other)==null,"other profile exposed");
        });
        Test("multiplayer menu returns before blocked archive scan",root=>{
            var entry=Won(root);
            var gate=Field<SemaphoreSlim>("historyScan");
            Check(gate.Wait(2000),"history worker gate");
            Task<bool> pending;
            try{
                pending=WaitEnd(entry);
                Check(!pending.IsCompleted,"menu read victory history synchronously");
            }finally{gate.Release();}
            Check(pending.GetAwaiter().GetResult(),"queued victory lost");
        });
        Test("delayed history, stale callbacks, uncertain legacy marker",root=>{
            var e=Won(root);var file=Path.Combine(HistoryPath,WinFile);var raw=File.ReadAllBytes(file);
            File.Delete(file);var pending=WaitEnd(e);Check(!pending.IsCompleted,"no grace interval");
            File.WriteAllBytes(file,raw);Check(pending.GetAwaiter().GetResult(),"late history ignored");
            File.Delete(file);pending=WaitEnd(e);Invoke("NewSession");
            Check(pending.GetAwaiter().GetResult(),"stale prompt not dropped");
            Check(!WaitEnd(e).GetAwaiter().GetResult()&&File.ReadAllText(MarkerPath)==e.Id&&RecoveryFor(e)?.Id==e.Id,"unknown not recoverable");
            Change(e,"Manual");Check(WaitEnd(e).GetAwaiter().GetResult()&&Recent().Length==0&&RecoveryFor(e)==null,"manual archive");
            Change(e,"Open");Check(Recent().Single().Id==e.Id&&RecoveryFor(e)?.Id==e.Id,"manual undo");
            Catalog.Retire(e.Id,e.Revision,"abandoned");Check(WaitEnd(e).GetAwaiter().GetResult()&&Recent().Length==0,"abandoned");
        });
        LifecycleTests();
        if(Environment.GetEnvironmentVariable("CREW_SITE") is string site){
            Test("isolated site replay",root=>SiteReplay(root,site,false));
            Test("isolated site replay with broken catalog and vault manifests",root=>SiteReplay(root,site,true));
        }
    }
    static void SiteReplay(RunCatalog root,string site,bool mixed){
        var c=Scoped(root);
        // Copy again into the newly hashed test scope. Never write under the supplied source path.
        foreach(var source in new[]{"catalog","history"}){
            string dir=Path.Combine(site,source);
            foreach(var path in Directory.GetFiles(dir,"*",SearchOption.AllDirectories)){
                var target=Path.Combine(source=="catalog"?c.RootPath:HistoryPath,Path.GetRelativePath(dir,path));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.Copy(path,target);
            }
        }
        string Fingerprint()=>Hash(string.Join("\n",Directory.GetFiles(root.RootPath,"*",SearchOption.AllDirectories).Order().Select(path=>path+Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))));
        string id=File.ReadAllText(MarkerPath);var e=ActiveEntry=c.Read(id);
        var vault=Vault(c);var owned=Items(c).Count(i=>i.Entry?.Owner==e.Owner);
        var backups=Items(vault).Count(i=>i.Entry?.Owner==e.Owner);
        var mainErrors=Items(c).Count(i=>i.Entry==null);var backupErrors=Items(vault).Count(i=>i.Entry==null);
        if(mixed){MixBroken(c);MixBroken(vault);File.WriteAllBytes(WorkingPath,c.ReadPayload(e));}
        string original=Fingerprint();
        Settings.PlayerId=e.Owner;
        var env=Sts2LanCoop.Mod.ModSyncInventory.Saves;
        var core=new SyncMod { Id="LanCrew",Version=LanCrew.Plugin.Version,Loaded=true,Fingerprint="core" };
        env.Publish(env.Begin(),e.ModProfile.Where(m=>m.Id is not ("LanCrew" or "Sts2LanLinux" or "sts2_lan_coop")).Append(core));
        try{
            var label=mixed?"mixed":"original";
            for(int i=0;i<2;i++){
                if(mixed)Check(Import()?.Id==id,"working slot dedup failed before rebuild");
                Check(State(e)=="Victory"&&WaitEnd(e).GetAwaiter().GetResult()&&RecoveryFor(e)==null,"site ending not verified");
                var recent=Recent();var native=Browser();
                var archived=Invoke<Array>("ScanHistory",c,e.Owner,4,CancellationToken.None,HistoryPath);
                int errors=native.Count(item=>item.Entry==null);
                Check(recent.Length==0&&native.Count==errors&&errors==mainErrors+(mixed?3:0)&&archived.Length==owned,"site defaults");
                int vaultErrors=Items(vault).Count(i=>i.Entry==null);
                Check(vaultErrors==backupErrors+(mixed?3:0)&&Invoke<Array>("ScanHistory",vault,e.Owner,2,CancellationToken.None,null).Length==backups,"site vault scan");
                Console.WriteLine($"site {label} pass {i+1}, owned={owned}, archived={archived.Length}, recent={recent.Length}, native={native.Count-errors}, errors={errors}/{vaultErrors}, backups={backups}, marker=Victory, notice=false");
            }
            Check(Fingerprint()==original,"scan changed files");
            Task.Run(()=>Measure("site-"+label,20,()=>Invoke<Array>("ScanHistory",c,e.Owner,0,CancellationToken.None,HistoryPath))).GetAwaiter().GetResult();
            if(mixed){
                using var run=JsonDocument.Parse(c.ReadPayload(e));
                string history=Path.Combine(HistoryPath,run.RootElement.GetProperty("start_time").GetInt64()+".run");
                File.Move(history,history+".held");
                Check(!WaitEnd(e).GetAwaiter().GetResult()&&Recent().Single().Id==id&&RecoveryFor(e)?.Id==id,"missing history lost recovery");
                Change(e,"Manual");Check(Recent().Length==0&&RecoveryFor(e)==null,"manual hide failed");
                Change(e,"Open");Check(Recent().Single().Id==id&&RecoveryFor(e)?.Id==id,"manual undo affected others");
                File.Delete(Invoke<string>("NotePath",c,e));
                var delayed=WaitEnd(e);Check(!delayed.IsCompleted,"history did not wait");
                File.Move(history+".held",history);
                Check(delayed.GetAwaiter().GetResult()&&RecoveryFor(e)==null&&Recent().Length==0,"delayed history not recognized");
            }
            Change(e,"Open");Check(Recent().Any(r=>r.Id==id)&&Browser().Any(r=>r.Id==id)&&RecoveryFor(e)?.Id==id,"site manual restore");
            Change(e,"Manual");Check(!Recent().Any(r=>r.Id==id),"site manual archive");
            File.Delete(Invoke<string>("NotePath",c,e));Check(Fingerprint()==original,"site files changed");
        }finally{Settings.PlayerId=42;env.Publish(env.Begin(),[core]);}
    }
}
