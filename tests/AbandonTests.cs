using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static TaskCompletionSource? deathGate,saveGate;
    static Task? death;
    static bool KillInScene(ref Task __result){
        async Task Finish(){
            await deathGate!.Task;
            var manager=RunManager.Instance;
            manager.OnEnded(false);
            if(endingFault=="replayed")SaveManager.Instance.DeleteCurrentMultiplayerRun();
        }
        __result=death=Finish();return false;
    }
    // Run the real synchronous event chain, with no ENet socket or scene objects.
    static IEnumerable<CodeInstruction> AbandonEffects(IEnumerable<CodeInstruction> instructions){
        foreach(var op in instructions){
            if(op.operand is MethodInfo m){
                if(m.DeclaringType?.Name is "NCapstoneContainer" or "NMapScreen" && m.Name=="get_Instance"){
                    op.opcode=OpCodes.Ldnull;op.operand=null;
                }else if(m.Name is "Flush" or "Destroy" or "Close" or "SendMessage" or "Info"){
                    var count=m.GetParameters().Length+(m.IsStatic?0:1);
                    for(int i=0;i<count;i++)yield return new CodeInstruction(OpCodes.Pop).MoveLabelsFrom(op);
                    continue;
                }
            }
            yield return op;
        }
    }
    static void AbandonTests(){
        HarmonyMethod Hook(string method)=>new(typeof(Tests),method);
        Hooks.Unpatch(AccessTools.Method(typeof(NetHostGameService),"Disconnect"),HarmonyPatchType.Prefix,Hooks.Id);
        var release=AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RunStorage),"ReleaseLanSlot"));
        Hooks.Unpatch(release,HarmonyPatchType.Transpiler,Hooks.Id);
        Hooks.Patch(release,transpiler:Hook(nameof(EngineEffects)));
        Hooks.CreateClassProcessor(typeof(LanAbandon)).Patch();
        var manager=RunManager.Instance;var saves=SaveManager.Instance;
        foreach(var method in new[]{AccessTools.Method(typeof(RunLobby),"AbandonRun"),AccessTools.Method(typeof(ENetHost),"StopHost"),
            AccessTools.Method(typeof(RunLobby),"OnDisconnected"),AccessTools.Method(typeof(RunManager),"Abandon"),
            AccessTools.GetDeclaredMethods(typeof(RunManager)).Single(m=>m.Name.EndsWith(".RunAbandoned")),
            AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RunManager),"AbandonInternal"))})
            Hooks.Patch(method,transpiler:Hook(nameof(AbandonEffects)));
        Hooks.Patch(AccessTools.Method(typeof(RunManager),"GuaranteeKillAllPlayers"),prefix:Hook(nameof(KillInScene)));
        Hooks.Patch(AccessTools.Method(typeof(RunManager),"LocalPlayerDisconnected"),prefix:Hook(nameof(OutsideEditor)));
        Hooks.Patch(AccessTools.Method(typeof(LanMobileLifecycle),"HostingEnded"),prefix:Hook(nameof(OutsideEditor)));
        Hooks.Patch(AccessTools.Method(PluginType,"End"),prefix:Hook(nameof(OutsideEditor)));
        Hooks.Patch(AccessTools.Method(typeof(RunStorage),"PathFor"),prefix:Hook(nameof(SoloPath)));
        void Set(string name,object? value)=>AccessTools.PropertySetter(typeof(RunManager),name).Invoke(manager,[value]);
        void Wait(Task task)=>task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        foreach(var scenario in new[]{"cloud-disconnect-first","cloud-end-first","cloud-pending","cloud-pending-conflict","cloud-no-files",
            "disconnect-first","end-first","no-main","no-backup","no-files","pending","pending-conflict","swapped-main",
            "swapped-backup","profile","replayed","next-room","vanilla"})Test("abandon native "+scenario,root=>{
            var mode=scenario.Replace("cloud-","");
            var c=Scoped(root);
            using var remote=mode==scenario?null:new MockCloud(mode!="no-files");
            deathGate=new();death=null;saveGate=null;deleted=0;endingFault=mode;
            RunEndFlow.Reset();SaveLibrary.FinishReload(false);SaveLibrary.Failed(null!);
            var store=Blank<GodotFileIo>();
            AccessTools.Field(typeof(GodotFileIo),"<SaveDir>k__BackingField").SetValue(store,Path.GetDirectoryName(WorkingPath));
            var writer=new RunSaveManager(1,remote==null?store:new CloudSaveStore(store,remote),null!);
            AccessTools.Field(typeof(SaveManager),"_runSaveManager").SetValue(saves,writer);
            var original=mode is "no-main" or "no-files"?null:Payload(95);
            var backup=mode is "no-backup" or "no-files"?null:Payload(93);
            if(original!=null)File.WriteAllBytes(WorkingPath,original);
            if(backup!=null)File.WriteAllBytes(WorkingPath+".backup",backup);
            void Pair(byte[]? main,byte[]? fallback){
                void Match(string path,byte[]? bytes)=>Check(bytes==null?!File.Exists(path):File.ReadAllBytes(path).SequenceEqual(bytes),mode+" altered "+path);
                Match(WorkingPath,main);Match(WorkingPath+".backup",fallback);
            }
            var run=endingRun=SaveLibrary.Decode(Payload(1));var initial=Save(c);
            NetHostGameService Start(){
                var host=GameBuild.Host();var transport=new ENetHost(host);
                AccessTools.Field(typeof(NetHostGameService),"_netHost").SetValue(host,transport);
                AccessTools.Field(typeof(ENetHost),"_isConnected").SetValue(transport,true);
                if(mode!="vanilla"){
                    AdmissionTransport.Reset();RunStorage.AcquireLanSlot(RunStorage.Lease.Inspect());
                    AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);
                    LanSession.BindHost(host,(int)AccessTools.Field(typeof(LanSession),"_generation").GetValue(null)!);
                }
                Set("State",RunState.FromSerializable(run));Set("NetService",host);Set("ShouldSave",true);Set("HasRunEnded",false);Set("IsAbandoned",false);
                Set("RunLobby",new RunLobby(run.GameMode,host,manager,manager.DebugOnlyGetState()!,[]));
                AccessTools.Field(typeof(RunManager),"_runHistoryWasUploaded").SetValue(manager,false);
                AccessTools.Field(typeof(SaveLibrary),"_ending").SetValue(null,false);
                AccessTools.Field(typeof(SaveLibrary),"_ended").SetValue(null,false);
                var entry=c.Commit(initial with{Id=Guid.NewGuid().ToString("N"),Revision="",Owner=Settings.PlayerId},Payload(1));
                AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[entry]);
                if(mode!="vanilla")Wait(writer.SaveRun(run,true));
                return host;
            }
            var host=Start();var oldLobby=manager.RunLobby!;
            var lease=RunStorage.Slot;var before=SaveLibrary.ActiveEntry!;var journal=lease!=null?File.ReadAllBytes(LeaseFile):null;
            if(mode=="end-first")deathGate.SetResult();
            Task? pending=null;
            if(mode.StartsWith("pending")){
                saveGate=new();run.SaveTime++;
                pending=saves.IncrementNumReloads(run,host.Type,true);
                Check(!pending.IsCompleted && saves.CurrentRunSaveTask is {IsCompleted:false},"no pending writer");
            }
            if(mode.StartsWith("swapped"))File.WriteAllBytes(WorkingPath+(mode=="swapped-main"?"":".backup"),unknown);
            manager.Abandon();
            Check(death!=null && !host.IsConnected && !LanSession.Active && manager.IsAbandoned && LanAbandon.Current==null,"missing disconnect or leaked abandon");
            if(mode=="vanilla"){
                deathGate.SetResult();Wait(death!);Pair(null,null);Check(deleted==2,"vanilla delete suppressed");return;
            }
            if(pending!=null){
                Check(ReferenceEquals(lease,RunStorage.Slot) && lease!.Exists,"returned before save");
                var again=RunStorage.ReleaseLanSlot();Check(!again.IsCompleted,"duplicate release skipped pending save");
                if(mode=="pending-conflict")File.WriteAllBytes(WorkingPath+".backup",unknown);
                deathGate.SetResult();Wait(death!);saveGate!.SetResult();
                if(mode=="pending-conflict")Fails<IOException>(()=>Wait(pending));else Wait(pending);
                Wait(again);Check(c.Read(before.Id).Revision==before.Revision,"published after disconnect");
            }
            if(mode.StartsWith("swapped") || mode=="pending-conflict"){
                deathGate.TrySetResult();Wait(death!);Wait(RunStorage.ReleaseLanSlot());
                Check(lease!.HasConflict() && File.ReadAllBytes(LeaseFile).SequenceEqual(journal!) && deleted==0,"unsafe conflict cleanup");
                Pair(mode=="swapped-main"?unknown:c.ReadPayload(before),mode=="swapped-main"?original:unknown);
                lease.PreserveConflictAndRestore(Path.Combine(c.RootPath,"kept"));Wait(RunStorage.ReleaseLanSlot());
            }
            Pair(original,backup);Check(!lease!.Exists && RunStorage.Slot==null,"lease not returned");
            if(mode=="next-room"){
                var next=Start();var newLease=RunStorage.Slot;var newEntry=SaveLibrary.ActiveEntry!;
                var files=Tree(root.RootPath);var generation=SaveLibrary.ArchiveGeneration;
                oldLobby.AbandonRun();host.OnDisconnected(new(MegaCrit.Sts2.Core.Entities.Multiplayer.NetError.HostAbandoned,true));
                deathGate.SetResult();Wait(death!);
                Check(LanSession.HostedService==next && !manager.HasRunEnded && !manager.IsAbandoned && ReferenceEquals(newLease,RunStorage.Slot) &&
                    generation==SaveLibrary.ArchiveGeneration && files.SequenceEqual(Tree(root.RootPath)),"old callback modified same-path room");
                run.SaveTime++;Wait(writer.SaveRun(run,true));Check(c.Read(newEntry.Id).Revision!=newEntry.Revision,"next room unusable");
                next.Disconnect(MegaCrit.Sts2.Core.Entities.Multiplayer.NetError.Quit,true);
            }else if(mode=="profile"){
                var path=WorkingPath;Scoped(new RunCatalog(Path.Combine(root.RootPath,"next")));
                File.WriteAllBytes(WorkingPath,Payload(5));File.WriteAllBytes(WorkingPath+".backup",Payload(6));
                deathGate.SetResult();Wait(death!);Pair(Payload(5),Payload(6));Check(!manager.HasRunEnded,"stale world entered new profile");
                WorkingPath=path;Catalog=c;
            }else{
                deathGate.TrySetResult();Wait(death!);Check(manager.HasRunEnded,"native ending did not finish");
                if(mode=="replayed"){saves.DeleteCurrentMultiplayerRun();oldLobby.AbandonRun();}
            }
            Wait(RunStorage.ReleaseLanSlot());Pair(original,backup);
            Check(!lease.Exists && deleted==(mode=="end-first"?2:0),"wrong native delete count "+deleted);
        });
        CloudTests();
    }
}
