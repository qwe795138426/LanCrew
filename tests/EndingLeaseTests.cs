using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Save;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static string endingFault="";
    static int deleted, increments;
    static byte[] unknown="foreign save"u8.ToArray();
    static bool LocalPath(ISaveStore store,string path,ref string __result){
        __result=store.GetFullPath(path);
        if(endingFault=="other-profile")__result=Path.Combine(Catalog.RootPath,"other-profile",Path.GetFileName(path));
        return false;
    }
    static bool DeleteLocal(GodotFileIo __instance,string path){
        var full=__instance.GetFullPath(path);
        if(endingFault=="vanilla"){Check(full==WorkingPath || full==WorkingPath+".backup" || otherCloudPath!=null &&
            (full==otherCloudPath || full==otherCloudPath+".backup"),"wrong vanilla path");File.Delete(full);deleted++;return false;}
        Check(full.StartsWith(WorkingPath+".") && full.Contains(".lan-end-"),"unclaimed native deletion");
        deleted++;
        if(endingFault=="fail-main" && deleted==1 || endingFault=="fail-backup" && deleted==2)return false;
        File.Delete(full);
        if(endingFault=="throw" && deleted==1)throw new IOException("injected deletion failure");
        if(endingFault=="during-delete" && deleted==1)File.WriteAllBytes(WorkingPath+".backup",unknown);
        return false;
    }
    static IEnumerable<CodeInstruction> EngineWriter(IEnumerable<CodeInstruction> instructions){
        yield return new(OpCodes.Ldarg_0);yield return new(OpCodes.Ldarg_1);yield return new(OpCodes.Ldarg_2);
        yield return CodeInstruction.Call(typeof(Tests),nameof(WriteLocalAsync));yield return new(OpCodes.Ret);
    }
    static async Task WriteLocalAsync(GodotFileIo store,string path,byte[] bytes){
        var full=store.GetFullPath(path);Check(full==WorkingPath || full==otherCloudPath,"non-isolated path");
        if(saveGate!=null)await saveGate.Task;
        if(File.Exists(full)){
            File.Copy(full,full+".backup.tmp",true);
            store.RenameFile(full+".backup.tmp",full+".backup");
        }
        await File.WriteAllBytesAsync(full+".tmp",bytes);
        if(endingFault=="late-main")File.WriteAllBytes(full,unknown);
        if(endingFault=="late-backup")File.WriteAllBytes(full+".backup",unknown);
        store.RenameFile(full+".tmp",full);
        if(endingFault=="bad-read")File.WriteAllBytes(full,unknown);
        if(endingFault=="foreign-read")File.WriteAllBytes(full,foreignRun);
    }
    static readonly byte[] foreignRun=System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(Payload(1)).Replace("TESTSEED","OTHERSEED"));
    static bool BeforeCount(ref bool forceInTest,ref Task __result){
        increments++;forceInTest=true;
        if(endingFault=="skip-count"){__result=Task.CompletedTask;return false;}
        if(endingFault=="mid-identity")AdmissionTransport.Register(new SlotReservations().Reserve(9999,2,"crew",[1],
            new PeerCapabilities{ReloadVersion=3,Platform="Linux"}));
        if(endingFault=="pre-write")File.WriteAllBytes(WorkingPath+".backup",unknown);
        return true;
    }
    static ulong TestClock()=>(ulong)Environment.TickCount64;
    static IEnumerable<CodeInstruction> EngineEffects(IEnumerable<CodeInstruction> instructions){
        foreach(var op in instructions){
            if(op.operand is MethodInfo m){
                if(m.DeclaringType==typeof(Godot.Time) && m.Name=="GetTicksMsec")op.operand=AccessTools.Method(typeof(Tests),nameof(TestClock));
                if(m.DeclaringType==typeof(Godot.GD) && m.Name is "Print" or "PushError" or "PushWarning"){
                    op.opcode=OpCodes.Pop;op.operand=null;
                }
            }
            yield return op;
        }
    }
    static bool TestState(SerializableRun save,ref RunState __result){
        var players=save.Players.Select(p=>{
            var player=Blank<Player>();AccessTools.Field(typeof(Player),"<NetId>k__BackingField").SetValue(player,p.NetId);
            AccessTools.Field(typeof(Player),"<Creature>k__BackingField").SetValue(player,Blank<Creature>());
            return player;
        }).ToList();
        __result=Blank<RunState>();AccessTools.Field(typeof(RunState),"_players").SetValue(__result,players);
        AccessTools.PropertySetter(typeof(RunState),"GameMode").Invoke(__result,[save.GameMode]);
        AccessTools.Field(typeof(RunState),"_currentRooms").SetValue(__result,new List<MegaCrit.Sts2.Core.Rooms.AbstractRoom>());
        return false;
    }
    static bool NoModels(SerializableRun save,ref SerializableRun __result){__result=save;return false;}
    static bool NoSceneLoad(ref Task __result){
        // InitializeShared is suppressed in this scene-less fixture. Provide the real
        // phase property for the noncombat retry, without skipping the loaded barrier.
        var property=AccessTools.Property(typeof(RunManager),"ActionQueueSynchronizer");
        var queue=System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(property.PropertyType);
        AccessTools.PropertySetter(property.PropertyType,"CombatState").Invoke(queue,[MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.NotInCombat]);
        AccessTools.PropertySetter(typeof(RunManager),"ActionQueueSynchronizer").Invoke(RunManager.Instance,[queue]);
        __result=Task.CompletedTask;return false;
    }
    // No Godot transition tree or combat singleton in the ending fixture. Only expose
    // the noncombat witness after LoadScene initialized the real queue phase.
    static bool EndingOpening(ref OpeningEvidence __result){
        var manager=RunManager.Instance;
        var loaded=manager.ActionQueueSynchronizer?.CombatState==MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.NotInCombat;
        __result=new(loaded?OpeningKind.Outside:OpeningKind.Transition,manager.ActionQueueSynchronizer,0,0,0);
        return false;
    }
    static bool RetryFrame(ref Task __result){__result=Task.Delay(1);return false;}
    static bool ClearEnding(RunManager manager){AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(manager,[null]);return false;}
    static bool RetryScene(string ending,ref string? __result){__result=endingFault=="guest-ask" || RunEndFlow.CanRetry(ending)?null:"expired";return false;}
    static bool waitingReported;
    static ReloadFrame endingDescription=null!;
    static string EndingState()=>ReloadStateCheck.Digest(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(endingRun,JsonSerializationUtility.GetTypeInfo<SerializableRun>()),[],"ending-scene-fixture");
    static bool EndingCapture(ref string __result){__result=EndingState();return false;}
    static bool PeerReply(ReloadFrame frame){
        frame=ReloadWire.Decode(ReloadWire.Encode(frame));endingFrames.Add(frame);
        if(frame.Operation=="probe")endingDescription=frame;
        void Receive(ulong peer,ReloadFrame reply){
            if(endingGuestDiverged && peer==3 && reply.Operation is "available" or "checked")reply=reply with{Detail="desync"};
            endingReplies.Add((peer,ReloadWire.Decode(ReloadWire.Encode(reply))));SlPacket(LanSession.HostedService!,peer,reply);
        }
        // Fail the reload publication, not the independent pre-commit recovery copy.
        if(endingFault=="publish" && frame.Operation=="verify")failManifest=true;
        ReloadFrame Reply(string op)=>endingDescription with{Operation=op,
            Detail=op is "available" or "checked"?"trusted":op is "state" or "reviewed" or "verified" or "finished"?frame.Detail:"",
            State=op is "state" or "reviewed" or "verified" or "finished"?EndingState():""};
        if(endingFault=="retry" && frame.Operation=="prepare"){
            Receive(2,Reply("ready"));
            Receive(3,frame with {Operation="progress",Detail="ready",Slots=[]});
            return false;
        }
        if(endingFault=="retry" && frame.Operation=="progress" && frame.Detail=="ready"){
            var wire=ReloadWire.Decode(ReloadWire.Encode(frame));
            waitingReported=wire.Slots.SequenceEqual(new[]{3UL});
            Receive(3,Reply("ready"));
            return false;
        }
        if(endingFault=="cancel" && frame.Operation=="probe"){QuickReload.Cancel();return false;}
        var op=frame.Operation switch{"probe"=>"available","prepare"=>"ready","check"=>"checked","inspect"=>"state","review"=>"reviewed","verify"=>"verified","rollback"=>"rolled-back","commit"=>"armed","setup"=>"built","load"=>"loaded","release"=>"finished",_=>null};
        if(op!=null)foreach(ulong peer in new[]{2UL,3UL})Receive(peer,Reply(op));
        return false;
    }
    static SerializableRun endingRun=null!;
    static bool SaveFromScene(ref SerializableRun __result){
        if(endingFault=="stale-session")AdmissionTransport.Reset();
        __result=endingRun;return false;
    }
    static PostRunProgressUpdateResult NoProgress(SaveManager saves,SerializableRun run,bool victory)=>PostRunProgressUpdateResult.Unsuccessful(run);
    // Keep OnEnded's native branch, save batch, ToSave result and delete call. Suppress
    // only game statistics, progress/achievement writes, history and external telemetry.
    static IEnumerable<CodeInstruction> EndingEffects(IEnumerable<CodeInstruction> instructions){
        foreach(var op in instructions){
            if(op.operand is MethodInfo method){
                if(method.Name=="UpdateProgressWithRunData"){
                    op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(NoProgress));
                }
                if(method.Name is "UpdatePlayerStatsInMapPointHistory" or "GetDreadStreak" or "AfterRunEnded" or "CreateRunHistoryEntry" or
                    "UploadRunMetrics" or "get_Progress" or "GetTotalNumberOfRuns" or "CalculateScore" or "IncrementArchitectDamage"){
                    var args=method.GetParameters().Length+(method.IsStatic?0:1);
                    for(int i=0;i<args;i++)yield return new CodeInstruction(OpCodes.Pop).MoveLabelsFrom(op);
                    if(method.ReturnType!=typeof(void))yield return new(method.ReturnType==typeof(int)?OpCodes.Ldc_I4_0:OpCodes.Ldnull);
                    continue;
                }
            }
            yield return op;
        }
    }
    static bool EndingTrustKeys(ref UntrustedRunKeys __result){__result=new(Path.Combine(Catalog.RootPath,"untrusted-fixture"));return false;}
    static IEnumerable<CodeInstruction> EndingFailEffects(IEnumerable<CodeInstruction> code){
        foreach(var op in EngineEffects(code)){
            if(op.operand is MethodInfo m){
                if(m.DeclaringType==typeof(MegaCrit.Sts2.Core.Nodes.NGame) && m.Name=="get_Instance"){op.opcode=OpCodes.Ldnull;op.operand=null;}
                if(m.DeclaringType==typeof(MegaCrit.Sts2.Core.Nodes.NGame) && m.Name=="ReturnToMainMenu"){op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(SlReturn));}
            }
            yield return op;
        }
    }
    static void InstallEndingBoundaries(){
        HarmonyMethod Hook(string name)=>new(typeof(Tests),name);
        void Skip(Type type,string name)=>Hooks.Patch(AccessTools.Method(type,name),prefix:Hook(nameof(OutsideEditor)));
        void Effects(MethodBase method)=>Hooks.Patch(method,transpiler:Hook(nameof(EngineEffects)));
        foreach(var method in new[]{AccessTools.AsyncMoveNext(AccessTools.Method(typeof(SaveLibrary),"EnsureSaved")),
            AccessTools.AsyncMoveNext(AccessTools.Method(typeof(SaveLibrary),"PublishReload")),AccessTools.Method(typeof(SaveLibrary),"CheckPoint")})
            Hooks.Unpatch(method,HarmonyPatchType.Transpiler,Hooks.Id);
        foreach(var t in new[]{typeof(GuardEndingFiles),typeof(TrackNativeWorkingWrites),typeof(GuardNativeRotation),typeof(ArchiveNativeSavePatch)})
            Hooks.CreateClassProcessor(t).Patch();
        InstallCloudBoundaries();
        Hooks.Patch(AccessTools.Method(typeof(RunManager),"ToSave"),prefix:Hook(nameof(SaveFromScene)));
        Hooks.Patch(AccessTools.Method(typeof(RunManager),"OnEnded"),transpiler:Hook(nameof(EndingEffects)));
        Hooks.CreateClassProcessor(typeof(EndingDeletion)).Patch();
        Hooks.Patch(AccessTools.Method(typeof(RunStorage),"NativePath"),prefix:Hook(nameof(LocalPath)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunSaveManager),"CurrentMultiplayerRunSavePath"),prefix:Hook(nameof(CloudProfilePath)));
        Hooks.Patch(AccessTools.Method(typeof(GodotFileIo),"DeleteFile"),prefix:Hook(nameof(DeleteLocal)));
        Hooks.Patch(AccessTools.Method(typeof(GodotFileIo),"WriteFileAsync",[typeof(string),typeof(byte[])]),
            transpiler:Hook(nameof(EngineWriter)));
        Hooks.Patch(AccessTools.Method(typeof(SaveManager),"IncrementNumReloads"),prefix:Hook(nameof(BeforeCount)));
        Hooks.Patch(AccessTools.Method(typeof(PeerVersionInfo),"LocalDefault"),prefix:Hook(nameof(TestPeerVersion)));
        Skip(typeof(MegaCrit.Sts2.Core.Logging.Logger),"GetIsRunningFromGodotEditor");
        foreach(var method in new[]{"InitializeShared","InitializeRunLobby","InitializeSavedRun"})Skip(typeof(RunManager),method);
        Hooks.Patch(AccessTools.Method(typeof(RunManager),"CanonicalizeSave"),prefix:Hook(nameof(NoModels)));
        Hooks.Patch(AccessTools.Method(typeof(RunState),"FromSerializable"),prefix:Hook(nameof(TestState)));
        foreach(var method in new[]{"Progress","Notice","RecoveryNotice"})Skip(typeof(ReloadUi),method);
        Skip(typeof(LanMobileLifecycle),"ProbeSaveAccess");Skip(typeof(NetHostGameService),"Disconnect");
        Hooks.Patch(AccessTools.Method(typeof(ReloadOpening),"Read"),prefix:Hook(nameof(EndingOpening)));
        Hooks.Patch(AccessTools.Method(typeof(ReloadStateCheck),"Capture"),prefix:Hook(nameof(EndingCapture)));
        Hooks.Patch(AccessTools.Method(typeof(RunStateTrust),"Mark"),prefix:Hook(nameof(SlMark)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStateTrust),"Keys"),prefix:Hook(nameof(EndingTrustKeys)));
        var q=typeof(QuickReload);
        foreach(var method in new[]{"BindScene","BroadcastBytes","RecordStage","Send"})Skip(q,method);
        foreach(var (method,hook) in new[]{("BlockReason",nameof(RetryScene)),("Frame",nameof(RetryFrame)),("ClearScene",nameof(ClearEnding)),
            ("LoadScene",nameof(NoSceneLoad)),("Broadcast",nameof(PeerReply))})Hooks.Patch(AccessTools.Method(q,method),prefix:Hook(hook));
        Effects(AccessTools.Inner(q,"Attempt").GetConstructors(BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance).Single());
        foreach(var name in new[]{"RequireLive","Phase","Commit","Succeed","Diagnostic","VerifyState"})Effects(AccessTools.Method(q,name));
        foreach(var name in new[]{"StartApproved","Everyone","Rollback","WaitForOpening"})Effects(AccessTools.AsyncMoveNext(AccessTools.Method(q,name)));
        foreach(var name in new[]{"Fail","WaitForSafeExit","DrainAbort"})Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(q,name)),transpiler:Hook(nameof(EndingFailEffects)));
        Effects(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RunEndFlow),"CheckFrozen")));
        InstallEndingConsentBoundaries();
    }
    static void EndingLeaseTests(){
        InstallEndingBoundaries();
        Settings.PlayerId=7100;
        var manager=RunManager.Instance;
        var saves=Blank<SaveManager>();
        AccessTools.Field(typeof(SaveManager),"_currentProfileId").SetValue(saves,1);
        AccessTools.Field(typeof(SaveManager),"_mockInstance").SetValue(null,saves);
        var cap=new PeerCapabilities{ReloadVersion=3,Platform="Linux"};
        void Guest(ulong id,ulong person)=>AdmissionTransport.Register(new SlotReservations().Reserve(person,id,"crew",[1],cap));
        void CheckBytes(string path,byte[]? data)=>Check(data==null?!File.Exists(path):File.ReadAllBytes(path).SequenceEqual(data),"wrong file "+path);
        void Pair(byte[]? main,byte[]? backup){CheckBytes(WorkingPath,main);CheckBytes(WorkingPath+".backup",backup);}
        void Wait(Task t)=>t.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
        foreach(var scenario in new[]{"victory","cloud-victory","retry","cloud-retry","cloud-missing-originals","missing-originals","fail-main","fail-backup","throw","during-delete","missing-main","missing-backup",
            "swap-main","swap-backup","other-profile","stale-session","wrong-run","no-guest","identity","no-ack","cancel","skip-count","mid-identity",
            "pre-write","late-main","late-backup","bad-read","foreign-read","publish",
            "trusted-choice","peer-desync","peer-desync-cancel","peer-desync-identity","peer-desync-lease","peer-desync-generation","peer-desync-session","peer-desync-checkpoint"})
        Test("ending lease native "+scenario,root=>{
            var mode=scenario.Replace("cloud-","");
            var c=Scoped(root);
            using var remote=scenario==mode?null:new MockCloud(mode!="missing-originals");
            endingFault="";deleted=increments=0;RunStateTrust.Reset();ResetEndingConsent();
            if(mode=="trusted-choice" || mode.StartsWith("peer-desync"))QuickReload.Reset();
            RunEndFlow.Reset();SaveLibrary.FinishReload(false);SaveLibrary.Failed(null!);
            AccessTools.Field(typeof(SaveLibrary),"_ending").SetValue(null,false);
            var store=Blank<GodotFileIo>();
            AccessTools.Field(typeof(GodotFileIo),"<SaveDir>k__BackingField").SetValue(store,Path.GetDirectoryName(WorkingPath));
            var writer=new RunSaveManager(1,remote==null?store:new CloudSaveStore(store,remote),null!);
            AccessTools.Field(typeof(SaveManager),"_runSaveManager").SetValue(saves,writer);
            var initial=Save(c);var run=SaveLibrary.Decode(Payload(1));run.Players[0].CurrentHp=31;
            var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(run,JsonSerializationUtility.GetTypeInfo<SerializableRun>());
            var entry=c.Commit(initial with{Id=Guid.NewGuid().ToString("N"),Revision="",Owner=Settings.PlayerId},bytes);
            AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[entry]);
            var original=mode=="missing-originals"?null:Payload(90);var backup=mode=="missing-originals"?null:Payload(89);
            if(original!=null){File.WriteAllBytes(WorkingPath,original);File.WriteAllBytes(WorkingPath+".backup",backup!);}
            var lease=RunStorage.Lease;RunStorage.AcquireLanSlot(lease.Inspect());exitSave=null;
            AdmissionTransport.Reset();var host=GameBuild.Host();var transport=new ENetHost(host);
            AccessTools.Field(typeof(NetHostGameService),"_netHost").SetValue(host,transport);
            AccessTools.Field(typeof(ENetHost),"_isConnected").SetValue(transport,true);
            AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[host]);
            AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);
            AccessTools.PropertySetter(typeof(LanSession),"LocalId").Invoke(null,[1UL]);
            AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(manager,[host]);
            AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(manager,[RunState.FromSerializable(run)]);
            Guest(2,7102);Guest(3,7103);AddPeer(host,2);if(mode!="no-guest")AddPeer(host,3);
            Wait(writer.SaveRun(run,true));entry=SaveLibrary.ActiveEntry!;bytes=c.ReadPayload(entry);Pair(bytes,original);
            if(scenario=="retry"){
                endingFault="guest-ask";ActiveEntry=entry;starts=confirms=0;
                var originalHost=Field<object>("watched");SetField("watched",host);
                SetField("options",Invoke<object>("ParseOptions","{\"AllowPeerReload\":true}"));
                var frame=new ReloadFrame{Operation="ask",Index=1,Session=AdmissionTransport.Session,Epoch=QuickReload.Epoch};
                try{
                    QuickReload.Receive(host,999,frame);QuickReload.Receive(host,2,frame with {Session="old"});
                    QuickReload.Receive(host,2,frame with {Epoch=frame.Epoch+1});
                    Check(!LanCrew.Plugin.Deciding && starts==0,"stranger or stale request reached Decide");
                    QuickReload.Receive(host,2,frame);
                    WaitDialog(()=>!LanCrew.Plugin.Deciding);
                    Check(starts==1 && confirms==0,"admitted guest direct request: "+notice);
                    QuickReload.Receive(host,2,frame);Check(!LanCrew.Plugin.Deciding && starts==1,"guest replay");
                    Console.WriteLine("PASS SL real host receive: current admitted guest, stranger, stale room/epoch, duplicate");
                }finally{SetField("watched",originalHost);SetField("options",Invoke<object>("ParseOptions","{}"));}
            }
            endingFault=mode;
            var journal=File.ReadAllBytes(LeaseFile);
            if(mode.StartsWith("swap-"))File.WriteAllBytes(WorkingPath+(mode=="swap-backup"?".backup":""),unknown);
            if(mode is "missing-main" or "missing-backup")File.Delete(WorkingPath+(mode=="missing-backup"?".backup":""));
            if(mode=="wrong-run")run.StartTime++;
            if(scenario=="retry")Hooks.CreateClassProcessor(typeof(RetireFinishedRun)).Patch();
            MegaCrit.Sts2.Core.Context.LocalContext.NetId=1;
            AccessTools.PropertySetter(typeof(RunManager),"ShouldSave").Invoke(manager,[true]);
            AccessTools.PropertySetter(typeof(RunManager),"HasRunEnded").Invoke(manager,[false]);
            AccessTools.Field(typeof(RunManager),"_runHistoryWasUploaded").SetValue(manager,false);
            endingRun=run;
            Check(manager.OnEnded(mode=="victory").run==run,"native ending result");
            var decision=AccessTools.Field(typeof(RunEndFlow),"_decision").GetValue(null);
            object? Get(string name)=>AccessTools.Field(decision!.GetType(),name).GetValue(decision);
            if(mode!="victory")Check(decision!=null && SpinWait.SpinUntil(()=>Get("Checking") is false,3000),"frozen check timeout: "+mode);
            void Exit(bool conflict=false){
                var before=Tree(Path.GetDirectoryName(WorkingPath)!);var ticket=File.ReadAllBytes(LeaseFile);
                Check(lease.HasConflict()==conflict,"wrong conflict state");
                AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[false]);
                Wait(RunStorage.ReleaseLanSlot());
                if(conflict){
                    Check(Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(before),"changed conflicting files");
                    CheckBytes(LeaseFile,ticket);Fails<IOException>(lease.Restore);
                    lease.PreserveConflictAndRestore(Path.Combine(c.RootPath,"conflicts"));
                }
                Pair(original,backup);Check(!lease.Exists,"did not release lease");
            }
            if(mode is "swap-main" or "swap-backup" or "missing-main" or "missing-backup" or "other-profile" or "stale-session" or "wrong-run"){
                Check(deleted==0,"untrusted removal");CheckBytes(LeaseFile,journal);
                Pair(mode=="swap-main"?unknown:mode=="missing-main"?null:bytes,mode=="swap-backup"?unknown:mode=="missing-backup"?null:original);
                Exit(mode is not ("other-profile" or "stale-session" or "wrong-run"));return;
            }
            if(mode=="during-delete"){Pair(null,unknown);Check(deleted==1,"deleted swapped backup");Exit(true);return;}
            var main=mode=="fail-main"?bytes:null;var second=mode is "fail-backup" or "throw"?original:null;
            Pair(main,second);Check(deleted==(mode is "throw" or "missing-originals"?1:2) && lease.BeginWrite().Current==lease.Inspect().Hashes,"incorrect deletion ticket");
            if(mode is "victory" or "throw"){Exit();return;}
            var point=(VerifiedSave?)Get("Checkpoint")??throw new Exception("freeze: "+Get("Error"));
            var token=(string)Get("Token")!;
            foreach(var peer in new[]{2UL,3UL})if(mode!="no-ack" || peer!=3)QuickReload.Receive(host,peer,new(){Operation="end-ready",Request=token,
                RunId=RunStorage.Key(run),Session=AdmissionTransport.Session,Epoch=QuickReload.Epoch});
            if(mode=="identity")Guest(2,9999);
            if(mode=="trusted-choice"){
                CheckTrustedEndingChoice(decision!);Exit();return;
            }
            if(mode.StartsWith("peer-desync")){
                CheckEndingConsent(decision!,point,mode);
                Exit(mode=="peer-desync-lease");return;
            }
            var count=QuickReload.Completed;journal=File.ReadAllBytes(LeaseFile);
            // Keep the local setup and the host barrier on one game thread. Failure
            // cancels both tasks, and returning from the host task alone isn't cleanup.
            var previous=SynchronizationContext.Current;
            using(var pump=new MainThreadPump()){
                SynchronizationContext.SetSynchronizationContext(pump);
                try{
                    failManifest=false;
                    var deadline=Environment.TickCount64+8000;
                    var retry=QuickReload.RetryEnding(token,point);
                    while(!retry.IsCompleted || QuickReload.Busy){
                        Check(Environment.TickCount64<deadline,"retry hung: "+mode+" "+QuickReload.LastFailure);
                        pump.Next()?.Invoke();
                    }
                    Wait(retry);
                }finally{failManifest=false;SynchronizationContext.SetSynchronizationContext(previous);}
            }
            if(mode is "retry" or "missing-originals" or "fail-main" or "fail-backup"){
                if(scenario=="retry"){
                    Check(waitingReported,"missing or spoofed waiting roster");
                    Console.WriteLine("PASS SL host progress: third peer pending until real ready, progress cannot acknowledge");
                }
                Check(QuickReload.Completed==count+1 && increments==1 && !RunEndFlow.Pending,"retry failed: "+QuickReload.LastFailure);
                var rewritten=c.ReadPayload(SaveLibrary.ActiveEntry!);var saved=SaveLibrary.Decode(rewritten);
                Check(saved.NumReloads==run.NumReloads+1,"count");Pair(rewritten,main??second);
                saved.SaveTime++;Wait(writer.SaveRun(saved,true));Pair(c.ReadPayload(SaveLibrary.ActiveEntry!),rewritten);
                Check(lease.BeginWrite().Current==lease.Inspect().Hashes,"stale write ticket");Exit();return;
            }
            Check(QuickReload.Completed==count && QuickReload.LastFailure!=null && c.Read(entry.Id).Revision==entry.Revision && c.ReadPayload(entry).SequenceEqual(bytes),"published failed retry");
            if(mode=="publish"){
                Check(increments==1 && SaveLibrary.Decode(File.ReadAllBytes(WorkingPath)).NumReloads==run.NumReloads+1,"no verified write");Exit();return;
            }
            CheckBytes(LeaseFile,journal);
            var conflict=mode is "pre-write" or "late-main" or "late-backup" or "bad-read" or "foreign-read";
            Check(increments==(conflict || mode is "skip-count" or "mid-identity"?1:0),"unexpected count path: "+QuickReload.LastFailure);
            Pair(mode is "late-main" or "bad-read"?unknown:mode=="foreign-read"?foreignRun:null,mode is "pre-write" or "late-backup"?unknown:null);Exit(conflict);
        });
        RunStateTrust.Reset();
    }
}
