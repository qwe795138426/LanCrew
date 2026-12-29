using System.Reflection;
using HarmonyLib;
using Godot;
using LanCrew;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static TaskCompletionSource<bool>? slRecoveryAnswer;
    static TaskCompletionSource? slRecoveryOpenGate,slRecoveryPostOpenGate;
    static TaskCompletionSource<bool>? slRecoveryWorkingGate;
    static RunEntry? slRecoveryTarget;
    static int slRecoveryAsks,slRecoveryOpens,slWorkingAsks;
    static bool SlRecoveryAsk(ref Task<bool> __result){slRecoveryAsks++;__result=slRecoveryAnswer?.Task??Task.FromResult(true);return false;}
    static bool SlRecoveryWorkingAsk(ref Task<bool> __result){slWorkingAsks++;__result=slRecoveryWorkingGate?.Task??Task.FromResult(true);return false;}
    static bool SlRecoveryAvailable(ref bool __result){__result=true;return false;}
    static string slRecoveryMode="";
    static Action<string>? slRecoveryMutation;
    static int slRecoveryAborts,slRecoveryCompleted;
    static bool SlRecoveryDigest(SerializableRun save,ref string __result){__result=SlDigest(SlBytes(save));return false;}
    static void SlRecoveryResult(ref Task __result){__result=Observe(__result);async Task Observe(Task task){await task;slRecoveryCompleted++;}}
    static bool SlRecoveryAbort(){slRecoveryAborts++;return false;}
    static bool SlRecoveryMenu(ref Task<NMultiplayerSubmenu> __result){__result=Task.FromResult<NMultiplayerSubmenu>(null!);return false;}
    // Only the native lobby/network creation boundary is replaced. The production recovery
    // wrapper, both confirmations/guards, ordinary Acquire and post-open verification run.
    static bool SlRecoveryOpen(RunEntry? resume,CancellationToken stop,ref Task<NetHostGameService> __result){__result=Open();return false;
        async Task<NetHostGameService> Open(){
            slRecoveryTarget=resume;
            if(slRecoveryOpenGate!=null)await slRecoveryOpenGate.Task;
            var selected=await WorkingSlotAccess.Acquire(null!,resume,stop);
            Check(selected!=null && selected.Value.Source==Plugin.Source(resume!),"ordinary acquisition did not validate recovered target");
            slRecoveryOpens++;
            Invoke("NewSession");stop.ThrowIfCancellationRequested(); // an approved opener must survive retirement of its old UI decision
            var gen=AccessTools.Field(typeof(LanSession),"_generation");gen.SetValue(null,(int)gen.GetValue(null)!+1);
            AdmissionTransport.Reset();
            var host=GameBuild.Host();var transport=new ENetHost(host);
            AccessTools.Field(host.GetType(),"_netHost").SetValue(host,transport);AccessTools.Field(transport.GetType(),"_isConnected").SetValue(transport,true);
            AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[host]);
            AccessTools.PropertySetter(typeof(LanSession),"ResumeEntry").Invoke(null,[resume]);
            AccessTools.PropertySetter(typeof(LanSession),"LocalId").Invoke(null,[1UL]);
            AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);
            AdmissionTransport.Saved=new SavedLobby(AdmissionTransport.Session,resume!,SaveLibrary.Decode(selected!.Value.Bytes),ModSyncInventory.LastEnvironment,RunStorage.Scope);
            if(slRecoveryPostOpenGate!=null)await slRecoveryPostOpenGate.Task;
            else if(slRecoveryMode.StartsWith("return-"))slRecoveryMutation!(slRecoveryMode[7..]);
            return host;
        }
    }
    static int slRecoveryNotices;
    static Exception? slSealFailure;
    static void SlObserveSeal(Exception? __exception)=>slSealFailure=__exception;
    static void SlCountRecoveryNotice()=>slRecoveryNotices++;
    static void SlEndHost(){
        AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(RunManager.Instance,[null]);
        AccessTools.Method(typeof(LanSession),"End").Invoke(null,[]);
    }
    static void SlRecoveryExitTests(){
        var seal=AccessTools.Method(PluginType,"SealReloadRecovery");
        Hooks.Patch(seal,finalizer:new HarmonyMethod(typeof(Tests),nameof(SlObserveSeal)));
        var diagnostics=true;
        var notice=AccessTools.Method(typeof(ReloadUi),"RecoveryNotice");
        var release=AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RunStorage),"ReleaseLanSlot"));
        Hooks.Patch(notice,postfix:new HarmonyMethod(typeof(Tests),nameof(SlCountRecoveryNotice)));
        Hooks.Patch(release,transpiler:new HarmonyMethod(typeof(Tests),nameof(EngineEffects)));
        try{
            foreach(var mode in new[]{"normal","session","slot","room","deferred","hung"})
            Test("SL post-verify failure through managed End/Unwatch and seal: "+mode,c=>{
                slFault="publish-world";var point=SlSetup(c);slRecoveryNotices=0;slSealFailure=null;
                AccessTools.PropertySetter(typeof(LanSession),"ClientService").Invoke(null,[null]);
                Plugin.Watch(LanSession.HostedService!);
                var connection=Field<long>("connection");var session=Field<long>("session");var room=AdmissionTransport.Session;
                slReturnGate=new();RunEntry? copy=null;var old=Console.Error;using var raw=new StringWriter();
                try{
                    Console.SetError(raw);
                    SlPump(async ()=>{
                        var work=QuickReload.StartApproved("",point);
                        await SlUntil(()=>slReturned==1);
                        Check(slRestored==1 && slMarked>0 && RunStorage.Lease.Exists && !RunStorage.Lease.HasConflict(),"exit before protected rollback");
                        copy=(RunEntry)SlField("RecoveryCopy")!;
                        if(mode=="slot")File.WriteAllBytes(WorkingPath,unknown);
                        if(mode=="deferred"){
                            // ReturnToMainMenu finished before the host disconnect callback.
                            AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(RunManager.Instance,[null]);
                            slReturnGate.SetResult();await Task.Yield();
                        }
                        if(mode=="hung"){
                            slNow+=30001;QuickReload.Tick();
                            Check(slProgress.Contains("超时") && slMaskVisible && QuickReload.InputIsolated && slReturned==1 &&
                                slRecoveryNotices==0 && RunStorage.Lease.Exists,"timeout bypassed managed host teardown");
                        }
                        SlEndHost();
                        Check(!LanSession.Active && LanSession.HostedService==null && LanSession.LocalId==0 && AdmissionTransport.Session!=room &&
                            Field<long>("connection")==connection+1 && Field<object?>("watched")==null && Field<long>("session")==session,"End did not retire exactly the failed host");
                        if(mode=="session")Invoke("NewSession");
                        if(mode=="room")AdmissionTransport.Reset();
                        if(mode=="hung"){
                            QuickReload.Tick();await SlUntil(()=>!QuickReload.Busy);
                            Check(!slReturnGate.Task.IsCompleted && slReturned==1 && slRestored==1,"host waited on hung menu or retried restore");
                        }else if(mode!="deferred")slReturnGate.SetResult();
                        await work;
                    });
                }finally{Console.SetError(old);slReturnGate=null;}
                Check(slLoads==1 && !QuickReload.CanRetry && slRetryPrompts==0 && RunCatalog.SameRevision(c.Read(point.Entry.Id),point.Entry) &&
                    Invoke<bool>("Favorite",Vault(c),copy!) && SaveBrowse.ReadCheckedPayload(Vault(c),copy!).SequenceEqual(point.Bytes),"lost recovery point or retried committed SL");
                if(mode=="slot")Check(RunStorage.Slot is {Exists:true} slot && slot.HasConflict() && File.ReadAllBytes(WorkingPath).SequenceEqual(unknown),"conflicting slot overwritten");
                else Check(RunStorage.Slot==null && !RunStorage.Lease.Exists && File.ReadAllBytes(WorkingPath).SequenceEqual(Payload(90)) &&
                    File.ReadAllBytes(WorkingPath+".backup").SequenceEqual(Payload(89)),"original pair not returned");
                Console.WriteLine($"SEAL {mode} notices={slRecoveryNotices} lease={RunStorage.Lease.Exists} favorite=true retry=false exception={slSealFailure?.GetType().Name??"none"}");
                bool eligible=mode is "normal" or "deferred" or "hung";
                Check(eligible?slRecoveryNotices==1 && slSealFailure==null:slRecoveryNotices==0 && slSealFailure is IOException,"unexpected recovery entry after "+mode);
                var lines=raw.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Where(x=>x.Contains("SL recovery refused")).ToArray();
                diagnostics &= eligible?lines.Length==0:lines.SequenceEqual(["[LanCrew] SL recovery refused reason="+mode]);
            });
            Check(diagnostics,"missing or unsafe seal diagnostic");
        }finally{
            Hooks.Unpatch(seal,AccessTools.Method(typeof(Tests),nameof(SlObserveSeal)));
            Hooks.Unpatch(notice,AccessTools.Method(typeof(Tests),nameof(SlCountRecoveryNotice)));
            Hooks.Unpatch(release,AccessTools.Method(typeof(Tests),nameof(EngineEffects)));
        }
    }
    static void SlRecoveryEntryTests()
    {
        SlRecoveryExitTests();
        var ask=AccessTools.Method(PluginType,"Ask");var open=AccessTools.Method(typeof(LanSession),"Open");
        var menu=AccessTools.Method(PluginType,"RecoveryMenu");var menuAvailable=AccessTools.Method(PluginType,"RecoveryMenuAvailable");
        var abort=AccessTools.Method(typeof(LanSession),"AbortHost");
        var digest=AccessTools.Method(typeof(SavedLobby),"Digest");var wrapper=AccessTools.Method(PluginType,"OpenReloadRecovery");
        var available=AccessTools.Method(typeof(WorkingSlotAccess),"Available");var confirm=AccessTools.Method(typeof(NativeUi),"Confirm");
        Hooks.Patch(digest,prefix:new HarmonyMethod(typeof(Tests),nameof(SlRecoveryDigest)));
        Hooks.Patch(wrapper,postfix:new HarmonyMethod(typeof(Tests),nameof(SlRecoveryResult)));
        Hooks.Patch(ask,prefix:new HarmonyMethod(typeof(Tests),nameof(SlRecoveryAsk)));
        Hooks.Patch(menu,prefix:new HarmonyMethod(typeof(Tests),nameof(SlRecoveryMenu)));
        Hooks.Patch(menuAvailable,prefix:new HarmonyMethod(typeof(Tests),nameof(SlRecoveryAvailable)));
        Hooks.Patch(abort,prefix:new HarmonyMethod(typeof(Tests),nameof(SlRecoveryAbort)));
        Hooks.Patch(open,prefix:new HarmonyMethod(typeof(Tests),nameof(SlRecoveryOpen)));
        Hooks.Patch(available,prefix:new HarmonyMethod(typeof(Tests),nameof(SlRecoveryAvailable)));
        Hooks.Patch(confirm,prefix:new HarmonyMethod(typeof(Tests),nameof(SlRecoveryWorkingAsk)));
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(PluginType,"RecoverReload")),transpiler:new HarmonyMethod(typeof(Tests),nameof(SlEffects)));
        try{
            foreach(var mode in new[]{"confirm","cancel","owner","room","session","directory","revision","source","environment","slot","corrupt","ended","async-room","async-owner","async-slot","replay","return-owner","return-session","return-room","return-slot","return-environment","slot-target-ended","return-target-ended","return-target-replaced"})
            Test("SL explicit ordinary recovery capability + real working-slot acquisition: "+mode,c=>{
                slFault="ok";var point=SlSetup(c);
                var copy=Plugin.PreserveReloadPoint(c,point.Entry);
                if(mode=="confirm")PublishMods(TestCore with{Unavailable="fixture missing evidence"});
                var ticket=Plugin.PinReloadRecovery(LanSession.HostedService!,copy)!;
                if(mode=="confirm"){
                    Check(ModSyncInventory.LastEnvironment.Length==0,"missing empty digest fixture");
                    PublishMods(TestCore);
                }
                Check(ticket!=null,"host recovery not pinned");
                var owner=Settings.PlayerId;
                Settings.PlayerId++;
                Check(Plugin.PinReloadRecovery(LanSession.HostedService!,copy)==null,"wrong owner issued capability");Settings.PlayerId=owner;
                AccessTools.PropertySetter(typeof(LanSession),"LocalId").Invoke(null,[2UL]);
                Check(Plugin.PinReloadRecovery(LanSession.HostedService!,copy)==null,"guest issued host capability");
                AccessTools.PropertySetter(typeof(LanSession),"LocalId").Invoke(null,[1UL]);
                SlEndHost();
                RunStorage.ReleaseLanSlot().GetAwaiter().GetResult();
                Plugin.SealReloadRecovery(ticket!);
                var vault=Vault(c);var before=Tree(c.RootPath);var working=Tree(Path.GetDirectoryName(WorkingPath)!);
                slRecoveryMode=mode;slRecoveryAsks=slRecoveryOpens=slWorkingAsks=slRecoveryAborts=slRecoveryCompleted=0;slRecoveryAnswer=new();slRecoveryOpenGate=slRecoveryPostOpenGate=null;slRecoveryWorkingGate=null;slRecoveryTarget=null;
                var favoriteBefore=Tree(Path.Combine(vault.RootPath,copy.Id));byte[]? targetManifest=null,targetBytes=null;
                void Mutate(string change){
                    switch(change){
                        case "owner":Settings.PlayerId++;break;
                        case "room":AdmissionTransport.Reset();break;
                        case "session":SetField("session",(long)AccessTools.Field(PluginType,"session").GetValue(null)!+1);break;
                        case "directory":Catalog=new RunCatalog(Path.Combine(c.RootPath,"other"));break;
                        case "revision":ManifestAs(vault,copy with{Revision=Guid.NewGuid().ToString("N")});break;
                        case "source":ManifestAs(vault,copy with{SourceKey=new string('C',64)});break;
                        case "environment":ModSyncInventory.Saves.Publish(ModSyncInventory.Saves.Begin(),[new SyncMod{Id="LanCrew",Loaded=true,Fingerprint="core",Version=Plugin.Version},new SyncMod{Id="fixture-content",Loaded=true,Gameplay=true,Fingerprint="different",Version="1"}]);break;
                        case "slot":File.WriteAllBytes(WorkingPath,unknown);break;
                        case "corrupt":File.WriteAllBytes(FileAt(vault,copy,"native-run.save"),unknown);break;
                        case "target-ended":case "target-replaced":
                            var target=slRecoveryTarget!;targetManifest=File.ReadAllBytes(Manifest(c,target));targetBytes=c.ReadPayload(target);
                            Change(target,"Manual");
                            if(change=="target-replaced"){
                                var gen=AccessTools.Field(typeof(LanSession),"_generation");gen.SetValue(null,(int)gen.GetValue(null)!+1);
                                AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[GameBuild.Host()]);
                            }
                            break;
                        case "ended":foreach(var p in slLive.Players)p.CurrentHp=0;vault.Commit(copy,SlBytes(slLive));break;
                    }
                }
                slRecoveryMutation=Mutate;
                try{
                    SlPump(async ()=>{
                        var work=Plugin.RecoverReload(ticket!);
                        Check(slRecoveryAsks==1 && !work.IsCompleted && slRecoveryOpens==0,"missing explicit confirmation");
                        if(mode=="slot-target-ended")slRecoveryWorkingGate=new();
                        if(mode.StartsWith("return-target-"))slRecoveryPostOpenGate=new();
                        if(mode.StartsWith("async-"))slRecoveryOpenGate=new();else if(!mode.StartsWith("return-") && mode!="slot-target-ended")Mutate(mode);
                        slRecoveryAnswer.SetResult(mode!="cancel");
                        if(slRecoveryOpenGate!=null){Mutate(mode[6..]);slRecoveryOpenGate.SetResult();}
                        if(slRecoveryWorkingGate!=null){
                            await SlUntil(()=>slWorkingAsks==1);Check(!RunStorage.Lease.Exists && slRecoveryOpens==0,"borrowed slot before confirmation");
                            Mutate("target-ended");slRecoveryWorkingGate.SetResult(true);
                        }
                        if(slRecoveryPostOpenGate!=null){await SlUntil(()=>slRecoveryOpens==1);Mutate(mode[7..]);slRecoveryPostOpenGate.SetResult();}
                        await work;
                        await Plugin.RecoverReload(ticket!); // every outcome consumes the UI capability
                    });
                    Check(slRecoveryAsks==1 && slRecoveryOpens==(mode is "confirm" or "replay" || mode.StartsWith("return-")?1:0),"stale/canceled recovery opened a lobby or replayed");
                    Check(slRecoveryCompleted==(mode is "confirm" or "replay"?1:0),"production post-open guard did not complete/refuse correctly");
                    Check(slRecoveryAborts==(mode.StartsWith("return-") && mode!="return-target-replaced"?1:0),"async native return escaped final revalidation or aborted unrelated service");
                    if(mode.Contains("target-")){
                        Check(targetManifest!.SequenceEqual(File.ReadAllBytes(Manifest(c,slRecoveryTarget!))) && targetBytes!.SequenceEqual(c.ReadPayload(slRecoveryTarget!)) &&
                            favoriteBefore.SequenceEqual(Tree(Path.Combine(vault.RootPath,copy.Id))),"ending-marker fixture changed revision/payload/favorite");
                        if(mode=="slot-target-ended")Check(!RunStorage.Lease.Exists && RunStorage.Slot==null,"ended target acquired a slot");
                    }
                    if(mode=="cancel")Check(before.SequenceEqual(Tree(c.RootPath)),"canceled recovery wrote files");
                    if(mode is not ("slot" or "async-slot" or "return-slot"))Check(working.SequenceEqual(Tree(Path.GetDirectoryName(WorkingPath)!)),"recovery rewrote native working saves");
                    Check(Directory.Exists(Path.Combine(vault.RootPath,copy.Id)),"independent recovery copy removed");
                    Console.WriteLine($"ORDINARY-RECOVERY {mode}: confirmations={slRecoveryAsks} validatedAcquisitions={slRecoveryOpens} replayRejected=true noNativeWrite=true noNetwork=true postOpenAborts={slRecoveryAborts} completed={slRecoveryCompleted}");
                }finally{Settings.PlayerId=owner;Catalog=c;slRecoveryAnswer=null;slRecoveryOpenGate=slRecoveryPostOpenGate=null;slRecoveryWorkingGate=null;
                    ModSyncInventory.Saves.Publish(ModSyncInventory.Saves.Begin(),[new SyncMod{Id="LanCrew",Loaded=true,Fingerprint="core",Version=Plugin.Version}]);}
            });
        }finally{
            foreach(var pair in new[]{(ask,nameof(SlRecoveryAsk)),(open,nameof(SlRecoveryOpen)),(available,nameof(SlRecoveryAvailable)),(confirm,nameof(SlRecoveryWorkingAsk)),(menu,nameof(SlRecoveryMenu)),(menuAvailable,nameof(SlRecoveryAvailable)),(abort,nameof(SlRecoveryAbort)),(digest,nameof(SlRecoveryDigest)),(wrapper,nameof(SlRecoveryResult))})
                Hooks.Unpatch(pair.Item1,AccessTools.Method(typeof(Tests),pair.Item2));
        }
    }
}
