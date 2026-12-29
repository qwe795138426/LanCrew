using System.Text;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static TaskCompletionSource<bool> slotAnswer=new();
    static int slotQuestions,joinBegins;
    static string slotReason="";
    static bool AskSlot(string title,string text,string confirm,ref Task<bool> __result){
        Check(title.Contains("保留") && confirm=="保留并继续" && text.Contains("不会导入"),"ambiguous confirmation");
        slotQuestions++;slotReason=text;__result=slotAnswer.Task;return false;
    }
    static bool SlotKeys(ref UntrustedRunKeys __result){__result=TemporaryKeys;return false;}
    static bool JoinBoundary(){
        Check(RunStorage.Lease.Exists,"joined before protecting slot");joinBegins++;
        AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);return false;
    }
    static void SlotTests(){
        InstallRestartHarness();
        LeaseFileFailureTests();
        HarmonyMethod Hook(string name)=>new(typeof(Tests),name);
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStorage),"Lease"),prefix:Hook(nameof(TempLease)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStorage),"Scope"),prefix:Hook(nameof(SoloScope)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(SaveLibrary),"WorkingPath"),prefix:Hook(nameof(SoloPath)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(SaveLibrary),"Catalog"),prefix:Hook(nameof(TestCatalog)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStateTrust),"Keys"),prefix:Hook(nameof(SlotKeys)));
        Hooks.Patch(AccessTools.Method(typeof(RunStorage),"RequireIdle"),prefix:Hook(nameof(NoGameScan)));
        Hooks.Patch(AccessTools.Method(typeof(WorkingSlotAccess),"Available"),prefix:Hook(nameof(Valid)));
        Hooks.Patch(AccessTools.Method(typeof(NativeUi),"Confirm"),prefix:Hook(nameof(AskSlot)));
        Hooks.Patch(AccessTools.Method(typeof(ModSyncInventory),"CaptureStartup"),prefix:Hook(nameof(NoGameScan)));
        Hooks.Patch(AccessTools.Method(typeof(LanSession),"GetJoinBlockReason"),prefix:Hook(nameof(NoGameScan)));
        Hooks.Patch(AccessTools.Method(typeof(LanSession),"Begin"),prefix:Hook(nameof(JoinBoundary)));
        Hooks.Patch(AccessTools.Method(PluginType,"End"),prefix:Hook(nameof(NoGameScan)));
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RunStorage),"ReleaseLanSlot")),transpiler:Hook(nameof(LeaseBoundaries)));
        AccessTools.Field(typeof(LanSession),"_settings").SetValue(null,Settings);
        var menu=Blank<NMultiplayerSubmenu>();
        byte[] Old(int n)=>Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Payload(n)).Replace("TESTSEED","HISTORICAL"));
        void Reset(){slotAnswer=new();slotQuestions=joinBegins=0;slotReason="";}
        RunEntry Setup(RunCatalog root){
            Reset();PublishMods(TestCore);var entry=Save(Scoped(root));
            File.WriteAllBytes(WorkingPath,Old(3));File.WriteAllBytes(WorkingPath+".backup",Old(2));return entry;
        }
        void Wait(Task task)=>task.GetAwaiter().GetResult();
        Task Enter(string mode,RunEntry e)=> mode switch{
            "new"=>SaveLibrary.New(menu,"独立测试"),
            "select"=>SaveLibrary.Select(menu,e),
            _=>LanSession.Join(menu,new Endpoint("127.0.0.1",12345),_=>{},inspected:new AdmissionMessage{Resume=true})
        };
        void VerifyPair(){
            using var journal=JsonDocument.Parse(File.ReadAllBytes(LeaseFile));
            foreach(var (suffix,key) in new[]{("","Original"),(".backup","Backup")}){
                var saved=journal.RootElement.GetProperty(key);
                if(File.Exists(WorkingPath+suffix))Check(saved.GetBytesFromBase64().SequenceEqual(File.ReadAllBytes(WorkingPath+suffix)),"incorrect preservation");
                else Check(saved.ValueKind==JsonValueKind.Null,"unexpected preserved file");
            }
        }
        void Finish(string mode,Task task,RunEntry e){
            if(mode=="join"){
                try{Wait(task);throw new Exception("expected missing role rejection");}
                catch(InvalidOperationException ex){Check(ex.Message.Contains("角色")&&joinBegins==1,"join failed before admission");}
                Check(!LanSession.Active && !RunStorage.Lease.Exists,"failed join did not restore");joinBegins=0;
                Check(!Settings.RecentFriends.ContainsKey("127.0.0.1:12345"),"failed join created a recent friend");
            }else{
                Wait(task);VerifyPair();Check(SaveLibrary.ActiveEntry?.Id==(mode=="new"?null:e.Id),"wrong target");
            }
            Wait(RunStorage.ReleaseLanSlot());Wait(RunStorage.ReleaseLanSlot());
        }
        foreach(var mode in new[]{"new","select","join"}){
            Test("working slot "+mode+" no record, cancel, duplicate and retry",root=>{
                var e=Setup(root);var before=Tree(root.RootPath);var active=SaveLibrary.ActiveEntry;
                Fails<IOException>(()=>SaveLibrary.ImportWorking());var task=Enter(mode,e);
                Fails<InvalidOperationException>(()=>Wait(Enter(mode,e)));
                Check(slotQuestions==1 && slotReason.Contains("缺少配套") && !RunStorage.Lease.Exists,"prompt or lease leaked");
                slotAnswer.SetResult(false);Fails<OperationCanceledException>(()=>Wait(task));
                Check(SaveLibrary.ActiveEntry==active && Tree(root.RootPath).SequenceEqual(before) && joinBegins==0,"cancel mutated profile");
                Reset();slotAnswer.SetResult(true);Finish(mode,Enter(mode,e),e);
                Check(slotQuestions==1 && Tree(root.RootPath).SequenceEqual(before),"unknown save adopted");
                Fails<IOException>(()=>SaveLibrary.ImportWorking());
            });
            Test("working slot "+mode+" matching pair, mismatched revision, incompatible environment",root=>{
                var e=Setup(root);File.WriteAllBytes(WorkingPath,Payload(1));File.WriteAllBytes(WorkingPath+".backup",Payload(1));
                slotAnswer.SetResult(true);Finish(mode,Enter(mode,e),e);Check(slotQuestions==0,"matching record prompted");
                File.WriteAllBytes(WorkingPath+".backup",Payload(5));Finish(mode,Enter(mode,e),e);
                Check(slotQuestions==1 && slotReason.Contains("修订不同"),"different revision silently accepted");
                var bad=Catalog.Commit(e with {Id=Guid.NewGuid().ToString("N"),SourceKey=SourceKey(Old(3)),ModEnvironment="unknown"},Old(3));
                File.WriteAllBytes(WorkingPath,Old(3));var before=Tree(root.RootPath);
                Fails<InvalidOperationException>(()=>SaveLibrary.ImportWorking());Fails<InvalidOperationException>(()=>Wait(Enter("select",bad)));
                Finish(mode,Enter(mode,e),e);
                Check(slotQuestions==2 && slotReason.Contains("环境不符") && Tree(root.RootPath).SequenceEqual(before),"conflict bypass or overwritten");
            });
            Test("working slot "+mode+" changed files, failed scan, failed preservation and retry",root=>{
                var e=Setup(root);var scan=AccessTools.Field(typeof(ModSyncInventory),"_latest");
                PublishMods(TestCore with {Unavailable="scan failed"});scan.SetValue(null,Task.FromException<List<SyncMod>>(new IOException("scan")));
                Fails<IOException>(()=>Wait(Enter(mode,e)));Check(slotQuestions==0 && !RunStorage.Lease.Exists,"untrusted scan allowed switch");
                scan.SetValue(null,null);PublishMods(TestCore);
                foreach(var suffix in new[]{"",".backup"}){
                    Reset();var task=Enter(mode,e);File.WriteAllBytes(WorkingPath+suffix,Old(22));var before=Tree(root.RootPath);
                    slotAnswer.SetResult(true);Fails<IOException>(()=>Wait(task));
                    Check(slotQuestions==1 && Tree(root.RootPath).SequenceEqual(before) && joinBegins==0,"replacement lost");
                }
                Reset();var pending=Enter(mode,e);Directory.CreateDirectory(LeaseFile);slotAnswer.SetResult(true);
                Fails<IOException>(()=>Wait(pending));Check(joinBegins==0,"failed preservation joined");Directory.Delete(LeaseFile);
                var retry=Tree(root.RootPath);Reset();slotAnswer.SetResult(true);Finish(mode,Enter(mode,e),e);
                Check(retry.SequenceEqual(Tree(root.RootPath)),"preservation failure damaged original");
            });
        }
        Test("working slot missing catalog payload cannot be selected, unrelated target still works",root=>{
            var e=Setup(root);
            var broken=Catalog.Commit(e with {Id=Guid.NewGuid().ToString("N"),SourceKey=SourceKey(Old(3))},Old(3));
            File.Delete(FileAt(Catalog,broken,"native-run.save"));var before=Tree(root.RootPath);
            Fails<FileNotFoundException>(()=>Wait(Enter("select",broken)));
            Check(slotQuestions==0 && !RunStorage.Lease.Exists,"missing target was accepted");
            slotAnswer.SetResult(true);Finish("select",Enter("select",e),e);
            Check(slotReason.Contains("缺失") && Tree(root.RootPath).SequenceEqual(before),"missing revision not protected");
        });
        Test("working slot join cancelled while confirming",root=>{
            Setup(root);var before=Tree(root.RootPath);CancellationTokenSource? stop=null;
            var task=LanSession.Join(menu,new Endpoint("127.0.0.1",12345),s=>stop=s,inspected:new AdmissionMessage{Resume=true});
            stop!.Cancel();slotAnswer.SetResult(true);Fails<OperationCanceledException>(()=>Wait(task));
            Check(joinBegins==0 && before.SequenceEqual(Tree(root.RootPath)),"cancelled join switched session");
        });
        Test("working slot validates selected revision and scan again after confirmation",root=>{
            var e=Setup(root);var pending=Enter("select",e);var newer=Save(Catalog,2,e);slotAnswer.SetResult(true);
            Fails<InvalidOperationException>(()=>Wait(pending));Check(!RunStorage.Lease.Exists,"selected revision changed");
            Reset();pending=Enter("select",newer);PublishMods(TestCore,TestCore with {Id="gameplay",Gameplay=true});slotAnswer.SetResult(true);
            Fails<IOException>(()=>Wait(pending));Check(!RunStorage.Lease.Exists,"changed environment accepted");
            Reset();PublishMods(TestCore);File.Delete(WorkingPath);slotAnswer.SetResult(true);Finish("select",Enter("select",newer),newer);
            Check(slotQuestions==1 && !File.Exists(WorkingPath),"backup only");
            Reset();File.WriteAllText(WorkingPath,"{");var before=Tree(root.RootPath);
            try{Wait(Enter("new",newer));throw new Exception("damaged save accepted");}
            catch(InvalidDataException ex){Check(ex.Message.Contains("损坏"),"missing damaged file warning");}
            Check(slotQuestions==0 && Tree(root.RootPath).SequenceEqual(before),"damaged file adopted");
        });
        if(Directory.Exists("history-copy"))Test("working slot historical payload copies through all three entries",root=>{
            var e=Setup(root);int runs=0;
            foreach(var path in Directory.GetDirectories("history-copy")){
                var copy=new RunCatalog(path);var old=copy.List().Single();var bytes=copy.ReadPayload(old);
                File.WriteAllBytes(WorkingPath,bytes);File.WriteAllBytes(WorkingPath+".backup",bytes);var before=Tree(root.RootPath);
                foreach(var mode in new[]{"new","select","join"}){
                    Reset();slotAnswer.SetResult(true);Finish(mode,Enter(mode,e),e);
                    Check(slotQuestions==1 && before.SequenceEqual(Tree(root.RootPath)),"site copy modified");
                }
                runs++;
            }
            Check(runs>0,"no site copies");Console.WriteLine($"slot site runs={runs} entries={runs*3}");
        });
    }
}
