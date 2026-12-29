using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
static partial class Tests
{
    static ulong slNow;
    static string slFault="",slBlock="";
    static SerializableRun slLive=null!;
    static int slPublished,slRestored,slReturned,slRetryPrompts,slMarked,slLoads;
    static bool slAuto=true;
    static VerifiedSave slRetryPoint=null!;
    static Task? slRetried;
    static ReloadFrame? slLateFailure;
    static int slRetryRequests;
    static string slFailureKind="none";
    static void SlFailureAudit(object attempt,bool timedOut){
        if(ReferenceEquals(SlAttempt,attempt) && !(bool)AccessTools.Field(attempt.GetType(),"Recovering").GetValue(attempt)!){
            slFailureKind=timedOut?"timeout":(string)AccessTools.Field(attempt.GetType(),"FailureKind").GetValue(attempt)!;
            if(slFault=="drop-review")slReviewAtFailure=SlReadReview();
        }
    }
    static bool SlRequestRetry(ref Task __result){slRetryRequests++;__result=slRetried=QuickReload.StartApproved("",slRetryPoint);return false;}
    static readonly List<(ulong Target,ReloadFrame Frame)> slPackets=[];
    static readonly Dictionary<ulong,SlPeer> slPeers=[];
    sealed class SlPeer {
        public ReloadDownload? Download;
        public byte[] Live=[];
        public string State="";
    }
    static object? SlAttempt=>AccessTools.Field(typeof(QuickReload),"_attempt").GetValue(null);
    static object? SlField(string name)=>SlAttempt==null?null:AccessTools.Field(SlAttempt.GetType(),name)?.GetValue(SlAttempt)??AccessTools.Property(SlAttempt.GetType(),name)?.GetValue(SlAttempt);
    static void SlSet(string name,object? value)=>AccessTools.Field(typeof(QuickReload),name).SetValue(null,value);
    static void SlCall(string method,params object?[] args)=>AccessTools.Method(typeof(QuickReload),method).Invoke(null,args);
    static ulong SlClock()=>slNow;
    static TaskCompletionSource? slReturnGate;
    static Action? slExitAction;
    static int slExitPrompts;
    static bool slMaskVisible=true;
    static bool SlMask(bool visible){slMaskVisible=visible;return false;}
    static bool SlDismissMask()=>SlMask(false);
    static string slProgress="";
    static bool SlProgress(string text,Action? cancel){
        slProgress=text;Check(!string.IsNullOrWhiteSpace(text),"empty progress label for barrier");
        if(QuickReload.InputIsolated && cancel!=null){
            Check(text.Contains("返回主菜单") && text.Contains("隔离"),"exit prompt lacks visible instructions");
            slExitPrompts++;slExitAction=cancel;
        }
        return false;
    }
    static bool slSyncExitFault;
    static Task SlReturn(NGame? _) {
        slReturned++;
        if(slSyncExitFault)throw new IOException("synchronous exit failure");
        if(slReturnGate!=null)return slReturnGate.Task; // controlled cases drive cleanup separately
        AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(RunManager.Instance,[null]);
        return Task.CompletedTask;
    }
    static IEnumerable<CodeInstruction> SlEffects(IEnumerable<CodeInstruction> code){
        foreach(var op in EngineEffects(code)){
            if(op.operand is MethodInfo m){
                if(m==AccessTools.Method(typeof(Tests),nameof(TestClock)))op.operand=AccessTools.Method(typeof(Tests),nameof(SlClock));
                if(m.DeclaringType==typeof(NGame)&&m.Name=="get_Instance"){op.opcode=OpCodes.Ldnull;op.operand=null;}
                if(m.DeclaringType==typeof(NGame)&&m.Name=="ReturnToMainMenu") {op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(SlReturn));}
            }
            yield return op;
        }
    }
    static readonly List<ulong> slOpeningCaptures=[];
    static string SlOpeningCapture(IEnumerable<ulong> expected){slOpeningCaptures.Add(slNow);return ReloadStateCheck.Capture(expected);}
    static IEnumerable<CodeInstruction> SlWaitEffects(IEnumerable<CodeInstruction> code){
        foreach(var op in SlEffects(code)){
            if(op.operand is MethodInfo m && m==AccessTools.Method(typeof(ReloadStateCheck),"Capture"))op.operand=AccessTools.Method(typeof(Tests),nameof(SlOpeningCapture));
            yield return op;
        }
    }
    static void SlAssertCaptureSpacing(){
        Check(slOpeningCaptures.Count>=6,"missing full load/inspect/review sampling");
        var min=slOpeningCaptures.Zip(slOpeningCaptures.Skip(1)).Min(p=>p.Second-p.First);
        Check(min>=250,"full opening captures exceeded cross-round interval bound");
        Console.WriteLine($"CAPTURE-BOUND openingSamples={slOpeningCaptures.Count} minIntervalMs={min}");
    }
    static int slOpeningFrames;
    static OpeningKind slOpeningKind;
    static readonly object slRoom=new();
    static BlockingPlayerChoiceContext? slChoice;
    static bool SlOpening(ref OpeningEvidence __result){
        __result=new(slOpeningKind,slRoom,0,0,slLive.Players[0].CurrentHp);return false;
    }
    static bool SlFrame(ref Task __result){
        // Give all three local full samples their normal frames. Only advance to the
        // original deadline once the host is actually waiting solely on seat 3.
        if(slFault=="drop-review" && slReviewAtFailure==null && slHostReviews.Count==1 && SlReadReview() is {OnlyThirdMissing:true, OriginalDeadline:true}){
            if(slNow<slLoadDeadline){slReviewJumpFrom=slNow;slNow=slLoadDeadline;}
            else {slWaitedThroughDeadline=slNow==slLoadDeadline;slNow++;}
        }else if(slReviewWork?.IsCompleted!=false)slNow+=slFault is "drop-ready" or "drop-rollback" or "rollback-send-fault" or "late" or "opening-stuck" || slFault.StartsWith("client-timeout") ||
            slFault=="drop-finished" && (string?)SlField("Awaiting")=="finished" ||
            slFault=="drop-state" && (string?)SlField("ActualState") is {Length:>0}?1000UL:50UL;
        if(slLoads>0){
            slOpeningFrames++;
            if(slFault=="opening-stuck")slOpeningKind=OpeningKind.TurnStart;
            if(slFault is "opening-hooks" or "opening-delayed" or "opening-transient" or "opening-choice"){
                slOpeningKind=slOpeningFrames<3?OpeningKind.TurnStart:OpeningKind.Play;
                if(slOpeningFrames==1)slLive.Players[0].CurrentHp++;
                if(slFault=="opening-transient" && slOpeningFrames is >=4 and <=8)slOpeningKind=OpeningKind.TurnStart;
                int last=slFault=="opening-delayed"?18:slFault=="opening-choice"?14:10;
                if(slOpeningFrames==last)slLive.Players[0].CurrentHp--;
                if(slFault=="opening-delayed" && slOpeningFrames==12)slOpeningKind=OpeningKind.Actions;
                if(slFault=="opening-choice"){
                    if(slOpeningFrames==3){slChoice=new();ReloadChoices.Begin(slChoice,LanSession.LocalId);}
                    if(slOpeningFrames==9)ReloadChoices.End(slChoice!);
                    if(slOpeningFrames is >=3 and <=8)slOpeningKind=OpeningKind.Choice;
                    if(slOpeningFrames is >=9 and <=13)slOpeningKind=OpeningKind.Actions;
                    if(slOpeningFrames<14)Check(!slPackets.Any(x=>x.Frame.Operation is "state" or "verify"),"choice/auto effect verified early");
                }
            }
        }
        __result=Task.Delay(1);return false;
    }
    static bool SlBlockReason(ref string? __result){__result=(bool)AccessTools.Field(typeof(QuickReload),"_retryBlocked").GetValue(null)!?"rollback unconfirmed":slBlock.Length==0?null:slBlock;return false;}
    // Legacy lease scene fixture only; SL tests below execute production Mark + backup.
    static bool SlMark(){slMarked++;AccessTools.PropertySetter(typeof(RunStateTrust),"DivergenceGeneration").Invoke(null,[RunStateTrust.DivergenceGeneration+1]);AccessTools.PropertySetter(typeof(RunStateTrust),"Trusted").Invoke(null,[false]);return false;}
    static void SlMarked()=>slMarked++;
    static bool SlRetryPrompt(){slRetryPrompts++;return false;}
    // Observe the real async operations; do not replace publication, rollback or native SaveRun.
    static void SlRestore(byte[] bytes,ref Task __result)=>__result=Observe(__result);
    static async Task Observe(Task work){await work;slRestored++;}
    static volatile int slReplaceOnSnapshot;
    static long slRefresh;
    static void SlStageDrift(){
        if(slFault=="refresh-verified" && slRefresh==0 && SlField("Signals") is HashSet<string> got && got.Contains("state-verified")){
            var env=ModSyncInventory.Saves;
            var snap=AccessTools.Field(typeof(SaveEnvironmentCache),"current").GetValue(env)!;
            AccessTools.PropertySetter(snap.GetType(),"At").Invoke(snap,[Environment.TickCount64-305000]);
            AccessTools.Field(typeof(ModSyncInventory),"_latest").SetValue(null,new TaskCompletionSource<List<SyncMod>>().Task);
            slRefresh=env.Begin();
        }
        if(slFault=="publish-changed-env" && SlField("Signals") is HashSet<string> status && status.Contains("state-verified") && status.Add("fixture-changed"))
            PublishMods(TestCore,TestCore with{Id="ChangedRules",Gameplay=true});
        if(slFault=="publish-roster" && slReplaceOnSnapshot==0 && SlField("Signals") is HashSet<string> signalsAtStage && signalsAtStage.Contains("state-verified"))slReplaceOnSnapshot=1;
        if(slFault=="publish-capture" && SlField("Signals") is HashSet<string> verified && verified.Contains("state-verified") && verified.Add("fixture-write")){
            // A capture can start and finish entirely in the staging window.
            SaveLibrary.BeginCapture();SaveLibrary.EndCapture();
        }
        if(slFault=="publish-world" && SlField("Signals") is HashSet<string> signals && signals.Contains("state-verified") && !signals.Contains("fixture-drift")){
            signals.Add("fixture-drift");slLive.Players[0].CurrentHp++;
        }
    }
    static void SlPublish(ref Task __result){
        Check(((HashSet<string>)SlField("Signals")!).Contains("state-verified"),"published before cross-endpoint verification");
        __result=Published(__result);
        static async Task Published(Task work){await work;slPublished++;}
    }
    static bool SlSave(ref SerializableRun __result){
        if(slReplaceOnSnapshot==1 && slFault=="publish-roster"){
            // Simulate an extension callback during the full snapshot, *after*
            // the caller checked the peer identity but before publishing.
            slReplaceOnSnapshot=2;
            AdmissionTransport.Register(new SlotReservations().Reserve(9999,3,"guest",[1],new(){ReloadVersion=3,Platform="Linux"}));
        }
        __result=slLive;return false;
    }
    static NetFullCombatState SlCombat(SerializableRun live){
        object state=new NetFullCombatState();
        foreach(var field in typeof(NetFullCombatState).GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic))
            if(field.FieldType.IsGenericType&&field.FieldType.GetGenericTypeDefinition()==typeof(List<>))field.SetValue(state,Activator.CreateInstance(field.FieldType));
        foreach(var name in new[]{"Players","Creatures"})AccessTools.PropertySetter(typeof(NetFullCombatState),name).Invoke(state,[Activator.CreateInstance(AccessTools.Property(typeof(NetFullCombatState),name).PropertyType)]);
        AccessTools.PropertySetter(typeof(NetFullCombatState),"Rng").Invoke(state,[live.SerializableRng]);return (NetFullCombatState)state;
    }
    static bool SlFromRun(ref NetFullCombatState __result){__result=SlCombat(slLive);return false;}
    static byte[] SlBytes(SerializableRun live)=>JsonSerializer.SerializeToUtf8Bytes(live,JsonSerializationUtility.GetTypeInfo<SerializableRun>());
    static string SlDigest(byte[] bytes){var live=SaveLibrary.Decode(bytes,false);var w=new PacketWriter{WarnOnGrow=false};SlCombat(live).Serialize(w);return ReloadStateCheck.Digest(SlBytes(live),w.Buffer[..w.BytePosition],"|0|0");}
    static async Task SlLoad(object attempt){
        slLoads++;
        SlCall("Reply",attempt,"armed");
        await (Task)AccessTools.Method(typeof(QuickReload),"Signal").Invoke(null,[attempt,"setup"])!;
        if(LanSession.LocalId==1){
            slLive.NumReloads++;
            await ((RunSaveManager)AccessTools.Field(typeof(SaveManager),"_runSaveManager").GetValue(SaveManager.Instance)!).SaveRun(slLive,true);
        }
        SlCall("Reply",attempt,"built");
        await (Task)AccessTools.Method(typeof(QuickReload),"Signal").Invoke(null,[attempt,"load"])!;
        if(slFault=="local-world")slLive.Players[0].CurrentHp++;
        try{if(await (Task<QuickReload.OpeningSample?>)AccessTools.Method(typeof(QuickReload),"WaitForOpening").Invoke(null,[attempt,0])! is null)return;}
        catch(TimeoutException) when(slFault=="opening-stuck"){
            await (Task)AccessTools.Method(typeof(QuickReload),"Fail").Invoke(null,[attempt,"fixture opening timeout",LanSession.LocalId==1,true])!;return;
        }
        if(slFault.StartsWith("opening-") && slFault!="opening-stuck")Check(slOpeningFrames>=10,"loaded before opening settled");
        ((HashSet<string>)AccessTools.Field(attempt.GetType(),"Signals").GetValue(attempt)!).Add("locally-loaded");SlCall("Reply",attempt,"loaded");
    }
    static (TaskCompletionSource Ready,TaskCompletionSource Resume)? slVerifierGate;
    static void SlHoldVerifiedBytes(ref Task<byte[]> __result){
        if(slVerifierGate is not {} gate)return;
        __result=Hold(__result);
        async Task<byte[]> Hold(Task<byte[]> work){var bytes=await work;gate.Ready.SetResult();await gate.Resume.Task;return bytes;}
    }
    static readonly List<Task> slTasks=[];
    static void SlTrack(Task __result)=>slTasks.Add(__result);
    static async Task SlSafeLoad(object attempt){
        try{await SlLoad(attempt);}
        catch(OperationCanceledException){} // canceled fixture frame; production ReloadLocally owns failure/cleanup
    }
    static bool SlLoadBoundary(object attempt,ref Task __result){__result=SlSafeLoad(attempt);slTasks.Add(__result);return false;}
    static void SlPacket(INetGameService service,ulong sender,ReloadFrame frame){
        var bytes=ReloadWire.Encode(frame);
        if(service is NetHostGameService && frame.Operation=="reviewed" && frame.Detail.StartsWith("wait:",StringComparison.Ordinal))
            slWaitReviews.Add((sender,ReloadWire.Decode(bytes)));
        Check(!ReloadRouting.Route(service,sender,ref bytes),"SL leaked to native messages");
    }
    static bool SlToHost(byte[] __0,int __1,NetTransferMode __2){Check(__0.Length==__1&&__2==NetTransferMode.Reliable,"client transport");slPackets.Add((1,ReloadWire.Decode(__0)));return false;}
    static bool SlToGuest(ulong __0,byte[] __1,int __2,NetTransferMode __3){
        Check(__1.Length==__2&&__3==NetTransferMode.Reliable,"host transport");
        var f=ReloadWire.Decode(__1);slPackets.Add((__0,f));
        if(f.Operation=="failed" && slThrowFailed && __0==2){slFailureThrows++;Console.WriteLine("INJECT IOException: failed notification send to fixture peer 2");throw new IOException("injected failed notification send error");}
        if(f.Operation=="failed" && slFault=="publish-changed-env")return false; // lose every abort
        if(f.Operation=="failed" && slAuto && !(slFault=="publish-capture" && __0==3 && slPackets.Count(p=>p.Target==3 && p.Frame.Operation=="failed")==1)){
            SlPacket(LanSession.HostedService!,__0,f with{Operation="failed-ack"});return false;
        }
        if(!slAuto)return false;
        if(f.Operation=="load" && slLoadDeadline==0){slLoadAt=slNow;slLoadDeadline=(ulong)SlField("OpeningDeadline")!;}
        if(f.Operation=="release" && __0==3 && slOnRelease is {} onRelease){slOnRelease=null;slReviewWork=onRelease();}
        if(f.Operation=="probe" && __0==3 && slFault.StartsWith("client-timeout")){
            var failed=SlClientTimeout(f,slFault.Contains("prepare"));
            Check(slNow<(ulong)SlField("Deadline")!,"host timed out before client receipt");
            SlPacket(LanSession.HostedService!,3,failed);return false;
        }
        if(f.Operation=="rollback" && __0==3 && slFault.EndsWith("missing-rollback"))return false;
        if(f.Operation=="rollback" && __0==2 && slFault=="rollback-send-fault" &&
           slPackets.Count(p=>p.Target==2 && p.Frame.Operation=="rollback")==1)throw new IOException("fixture first rollback send");
        if(f.Operation=="probe" && slLateFailure is {} late){
            slLateFailure=null;
            using var callback=slFault=="late-cancel-throw" ? ((CancellationTokenSource)SlField("Stop")!).Token.Register(
                ()=>throw new IOException("fixture preflight cancellation")) : default;
            SlPacket(LanSession.HostedService!,3,late with{Operation="failed"});return false;
        }
        var p=slPeers[__0];
        if(f.Operation=="commit" && slFault=="partial-commit" && __0==3)throw new IOException("injected second commit send failure");
        if(f.Operation=="probe")p.Download=new(f.Length,f.Digest);
        if(f.Operation=="chunk"){
            if(slFault=="missing-chunk"&&__0==3)return false;
            var data=f.Data.ToArray();if(slFault=="tamper-chunk"&&__0==3)data[0]^=1;
            p.Download!.Add(f.Index,data);return false;
        }
        string? reply=f.Operation switch{"probe"=>"available","prepare"=>"ready","check"=>"checked","commit"=>"armed","setup"=>"built","load"=>"loaded","inspect"=>"state","review"=>"reviewed","verify"=>"verified","release"=>"finished","rollback"=>"rolled-back",_=>null};
        if(reply==null)return false;
        if((slFault=="drop-ready"||slFault=="drop-rollback"||slFault=="rollback-send-fault"||slFault=="late")&&__0==3&&reply=="ready" ||
           slFault=="drop-rollback"&&__0==3&&reply=="rolled-back" || slFault=="drop-state"&&__0==3&&reply=="state" ||
           slFault=="drop-finished"&&__0==3&&reply=="finished" || slFault=="drop-review"&&__0==3&&reply=="reviewed"){
            // Duplicate, old epoch/request and a non-member must not fill the missing seat.
            foreach(var bad in new[]{f with{Operation=reply},f with{Operation=reply,Epoch=f.Epoch+1},f with{Operation=reply,Request=Guid.NewGuid().ToString("N")}})
                SlPacket(LanSession.HostedService!,4,bad);
            SlPacket(LanSession.HostedService!,3,f with{Operation=reply,Epoch=f.Epoch+1});
            SlPacket(LanSession.HostedService!,3,f with{Operation=reply,Request=Guid.NewGuid().ToString("N")});
            if(reply=="rolled-back"){
                SlPacket(LanSession.HostedService!,3,f with{Operation=reply,Session="prior-room"});
                SlPacket(LanSession.HostedService!,3,f with{Operation=reply,Digest="wrong"});
            }
            if(reply=="ready")SlPacket(LanSession.HostedService!,2,f with{Operation="ready"});
            SlPacket(LanSession.HostedService!,2,f with{Operation="progress",Detail=reply,Slots=[]});return false;
        }
        if(slFault=="native-divergence"&&__0==3&&reply=="state")RunStateTrust.Mark();
        var response=f with{Operation=reply,Detail=reply is "available" or "checked"?"trusted":reply is "state" or "reviewed" or "verified" or "finished"?f.Detail:""};
        if(f.Operation=="prepare"){
            try{p.Live=p.Download!.Complete();}catch(InvalidDataException){response=response with{Operation="failed",Detail="fixture invalid download"};}
        }
        if(reply is "state" or "reviewed"){
            if(slFault is "rng-progress" or "cards-progress"){
                if(reply=="reviewed" && __0==2 && f.Detail=="1")p.Live=SlAdvance(p.Live,slFault);
                if(reply=="state" && __0==2 && f.Detail=="2"){
                    slLive=SaveLibrary.Decode(SlAdvance(SlBytes(slLive),slFault),false);
                    slPeers[3].Live=SlAdvance(slPeers[3].Live,slFault);
                }
            }
            if(reply=="state" && slFault=="staggered" && __0==3 && f.Detail=="1"){
                slLive.Players[0].CurrentHp++;
                foreach(var peer in slPeers.Values){var next=SaveLibrary.Decode(peer.Live,false);next.Players[0].CurrentHp++;peer.Live=SlBytes(next);}
                SlPacket(LanSession.HostedService!,2,f with {Operation="state",State="",Detail="wait:"+f.Detail});
            }
            var live=SaveLibrary.Decode(p.Live,false);
            if(slFault=="remote-world"&&__0==3)live.Players[1].CurrentHp++;
            p.State=SlDigest(SlBytes(live));response=response with{State=p.State};
            if(slUseWaitReview && reply=="reviewed" && __0==2 && f.Detail=="1")
                response=response with{Detail="wait:"+f.Detail,State=""}; // production client invalidation, not a replacement digest
        }
        if((slFault=="late-world" && reply=="finished" || slFault=="verify-world" && reply=="verified") && __0==3)slLive.Players[0].CurrentHp++;
        if(reply is "verified" or "finished")response=response with{State=p.State};
        if(__0==3 && (slFault=="empty-verified" && reply=="verified" || slFault=="empty-finished" && reply=="finished"))response=response with{State=""};
        if(slFault=="peer-desync"&&__0==3&&reply is "available" or "checked")response=response with{Detail="desync"};
        if(slFault=="peer-changed"&&__0==3&&reply=="checked")response=response with{Detail="desync"};
        if(slFault=="wrong-description"&&__0==3&&reply=="ready")response=response with{Digest=new string('B',64)};
        if(slFault=="version"&&__0==3&&reply=="available")response=response with{Safety=0};
        if((slFault=="identity"&&reply=="checked" || slFault=="late-identity"&&reply=="finished")&&__0==3)AdmissionTransport.Register(new SlotReservations().Reserve(9999,3,"guest",[1],new(){ReloadVersion=3,Platform="Linux"}));
        SlPacket(LanSession.HostedService!,__0,response);
        return false;
    }
    static void SlPump(Func<Task> work){
        var prior=SynchronizationContext.Current;using var pump=new MainThreadPump();SynchronizationContext.SetSynchronizationContext(pump);
        try{var task=work();var until=Environment.TickCount64+6000;
            while(!task.IsCompleted || QuickReload.Busy || slTasks.Any(t=>!t.IsCompleted)){if(task.IsFaulted)task.GetAwaiter().GetResult();Check(Environment.TickCount64<until,"SL test stalled: "+slFault+" "+QuickReload.LastFailure);pump.Next()?.Invoke();}
            task.GetAwaiter().GetResult();foreach(var background in slTasks)background.GetAwaiter().GetResult();slTasks.Clear();
        }finally{SynchronizationContext.SetSynchronizationContext(prior);}
    }
    static void SlException(Exception? __exception){if(__exception!=null)Console.WriteLine("FIXTURE EXCEPTION "+__exception.GetType().Name);}
    static void SlInstall(){
        Settings.PlayerId=8101;
        foreach(var hook in new[]{typeof(ReloadChoiceBegun),typeof(ReloadChoiceEnded),typeof(ReloadBlockPlay),typeof(ReloadBlockUnrelated)})Hooks.CreateClassProcessor(hook).Patch();
        foreach(var m in new[]{AccessTools.Method(typeof(ReloadStateCheck),"Capture"),AccessTools.Method(typeof(Tests),"SlDigest"),AccessTools.Method(typeof(QuickReload),"InspectState")})
            Hooks.Patch(m,finalizer:new HarmonyMethod(typeof(Tests),nameof(SlException)));
        void Patch(Type t,string name,string hook)=>Hooks.Patch(AccessTools.Method(t,name),prefix:new HarmonyMethod(typeof(Tests),hook));
        void Skip(Type t,string name)=>Patch(t,name,nameof(OutsideEditor));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(GameBuild),"Version"),prefix:new HarmonyMethod(typeof(Tests),nameof(TestVersion)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(NetClientGameService),"IsConnected"),prefix:new HarmonyMethod(typeof(Tests),nameof(SlConnected)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(SaveLibrary),"Catalog"),prefix:new HarmonyMethod(typeof(Tests),nameof(TestCatalog)));
        Patch(typeof(PeerVersionInfo),"LocalDefault",nameof(TestPeerVersion));Skip(typeof(MegaCrit.Sts2.Core.Logging.Logger),"GetIsRunningFromGodotEditor");
        AccessTools.Field(typeof(LanSession),"_settings").SetValue(null,Settings);
        AccessTools.Field(typeof(SaveManager),"_mockInstance").SetValue(null,Blank<SaveManager>());
        foreach(var name in new[]{"Notice","Hide","Reset","RecoveryNotice"})Patch(typeof(ReloadUi),name,nameof(SlDismissMask));
        Patch(typeof(ReloadUi),"Progress",nameof(SlProgress));
        Patch(typeof(ReloadUi),"SetMaskVisible",nameof(SlMask));
        Skip(typeof(ReloadUi),"OfferClose");
        Skip(typeof(ReloadUi),"FocusExit"); // keep the production exit prompt and action binding
        Patch(typeof(ReloadUi),"RetryNotice",nameof(SlRetryPrompt));
        Hooks.Patch(AccessTools.Method(typeof(RunStateTrust),"Mark"),postfix:new HarmonyMethod(typeof(Tests),nameof(SlMarked)),transpiler:new HarmonyMethod(typeof(Tests),nameof(EngineEffects)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStateTrust),"Keys"),prefix:new HarmonyMethod(typeof(Tests),nameof(EndingTrustKeys)));
        foreach(var name in new[]{"Record","Flush"})Hooks.Patch(AccessTools.Method(typeof(LanStateTrace),name),transpiler:new HarmonyMethod(typeof(Tests),nameof(EngineEffects)));
        Skip(typeof(LanMobileLifecycle),"ProbeSaveAccess");Skip(typeof(NetHostGameService),"Disconnect");Skip(typeof(NetClientGameService),"SetGameLoading");
        Skip(typeof(NetClientGameService),"Disconnect");
        // Exercise the real watchdog, never poll native input or a live transport.
        Skip(typeof(ReloadUi),"CheckHotkey");Skip(typeof(NetClientGameService),"Update");Skip(typeof(NetHostGameService),"Update");
        var environment=ModSyncInventory.Saves;
        environment.Publish(environment.Begin(),[new SyncMod{Id="LanCrew",Loaded=true,Fingerprint="core",Version=LanCrew.Plugin.Version}]);
        Patch(typeof(RunState),"FromSerializable",nameof(TestState));Patch(typeof(RunManager),"CanonicalizeSave",nameof(NoModels));
        Patch(typeof(ReloadOpening),"Read",nameof(SlOpening));
        Patch(typeof(RunManager),"ToSave",nameof(SlSave));Patch(typeof(NetFullCombatState),"FromRun",nameof(SlFromRun));
        Patch(typeof(ENetHost),"SendMessageToClient",nameof(SlToGuest));Patch(typeof(ENetClient),"SendMessageToHost",nameof(SlToHost));
        Hooks.Patch(AccessTools.Method(typeof(ReloadDownload),"VerifyAsync"),postfix:new HarmonyMethod(typeof(Tests),nameof(SlExpireVerification)));
        Hooks.Patch(AccessTools.Method(typeof(ReloadDownload),"VerifyAsync"),postfix:new HarmonyMethod(typeof(Tests),nameof(SlHoldVerifiedBytes)));
        Hooks.Patch(AccessTools.Method(typeof(RunCatalog),"StageStamp"),postfix:new HarmonyMethod(typeof(Tests),nameof(SlStageDrift)));
        Hooks.Patch(AccessTools.Method(typeof(SaveLibrary),"PublishReload"),postfix:new HarmonyMethod(typeof(Tests),nameof(SlPublish)));
        Hooks.Patch(AccessTools.Method(typeof(SaveLibrary),"RestoreReloadPoint"),postfix:new HarmonyMethod(typeof(Tests),nameof(SlRestore)));
        SlInstallDisk();
        Hooks.Patch(AccessTools.Method(typeof(QuickReload),"Fail"),prefix:new HarmonyMethod(typeof(Tests),nameof(SlFailureAudit)));
        Patch(typeof(QuickReload),"Everyone",nameof(SlAuditReview));
        foreach(var name in new[]{"PrepareClient","InspectState","ReviewState"})Hooks.Patch(AccessTools.Method(typeof(QuickReload),name),postfix:new HarmonyMethod(typeof(Tests),nameof(SlTrack)));
        var q=typeof(QuickReload);Patch(q,"BlockReason",nameof(SlBlockReason));Patch(q,"Frame",nameof(SlFrame));Patch(q,"ReloadLocally",nameof(SlLoadBoundary));Skip(q,"RecordStage");
        var effects=new HarmonyMethod(typeof(Tests),nameof(SlEffects));
        Hooks.Patch(AccessTools.Inner(q,"Attempt").GetConstructors(BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance).Single(),transpiler:effects);
        foreach(var name in new[]{"Tick","Receive","RequireLive","Phase","Commit","Succeed","NotifyFailure","Diagnostic","VerifyState"})Hooks.Patch(AccessTools.Method(q,name),transpiler:effects);
        foreach(var name in new[]{"StartApproved","Everyone","Fail","WaitForSafeExit","DrainAbort","Rollback","PrepareClient"})Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(q,name)),transpiler:effects);
        // Install before any caller is JITted, not after the soak has warmed tiered code.
        // The sample hold is inert unless the controlled interleaving explicitly arms it.
        Hooks.Patch(AccessTools.Method(q,"WaitForOpening"),postfix:new HarmonyMethod(typeof(Tests),nameof(SlHoldSample)));
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(q,"WaitForOpening")),transpiler:new HarmonyMethod(typeof(Tests),nameof(SlWaitEffects)));
    }
    static void SlInstallDisk(){
        HarmonyMethod Hook(string name)=>new(typeof(Tests),name);
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStorage),"Lease"),prefix:Hook(nameof(TempLease)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStorage),"Scope"),prefix:Hook(nameof(SoloScope)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(SaveLibrary),"WorkingPath"),prefix:Hook(nameof(SoloPath)));
        Hooks.Patch(AccessTools.Method(typeof(SaveLibrary),"Summarize"),prefix:Hook(nameof(SlSummary)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunSaveManager),"CurrentMultiplayerRunSavePath"),prefix:Hook(nameof(CloudProfilePath)));
        Hooks.Patch(AccessTools.Method(typeof(RunStorage),"NativePath"),prefix:Hook(nameof(LocalPath)));
        foreach(var type in new[]{typeof(TrackNativeWorkingWrites),typeof(GuardNativeRotation),typeof(ArchiveNativeSavePatch)})Hooks.CreateClassProcessor(type).Patch();
        Hooks.Patch(AccessTools.Method(typeof(GodotFileIo),"FileExists"),prefix:Hook(nameof(DiskExists)));
        Hooks.Patch(AccessTools.Method(typeof(GodotFileIo),"WriteFileAsync",[typeof(string),typeof(byte[])]),transpiler:Hook(nameof(EngineWriter)));
        foreach(var method in new[]{AccessTools.AsyncMoveNext(AccessTools.Method(typeof(ArchiveNativeSavePatch),"Capture")),
            AccessTools.AsyncMoveNext(AccessTools.Method(typeof(SaveLibrary),"RestoreReloadPoint"))})Hooks.Patch(method,transpiler:Hook(nameof(EngineEffects)));
    }
    static VerifiedSave SlSetup(RunCatalog c){
        QuickReload.Reset();RunStateTrust.Reset();AdmissionTransport.Reset();RunEndFlow.Reset();slPackets.Clear();slPeers.Clear();
        if(RunStorage.Slot is {Exists:true} prior)prior.Restore();
        WorkingPath=Path.Combine(Directory.CreateDirectory(Path.Combine(c.RootPath,"saves")).FullName,"current_run_mp.save");
        File.WriteAllBytes(WorkingPath,Payload(90));File.WriteAllBytes(WorkingPath+".backup",Payload(89));
        RunStorage.AcquireLanSlot(RunStorage.Lease.Inspect());
        var store=Blank<GodotFileIo>();store.SaveDir=Path.GetDirectoryName(WorkingPath)!;
        AccessTools.Field(typeof(SaveManager),"_currentProfileId").SetValue(SaveManager.Instance,1);
        AccessTools.Field(typeof(SaveManager),"_runSaveManager").SetValue(SaveManager.Instance,new RunSaveManager(1,store,null!));
        slOpeningCaptures.Clear();slReturnGate=null;slExitAction=null;slExitPrompts=0;slMaskVisible=true;slFailureKind="none";slOpeningFrames=0;slOpeningKind=OpeningKind.Outside;slChoice=null;
        slHostReviews.Clear();slWaitReviews.Clear();slReviewAtFailure=null;slLoadAt=slLoadDeadline=slReviewJumpFrom=0;slWaitedThroughDeadline=slUseWaitReview=false;
        slBlock="";slNow=100;slPublished=slRestored=slReturned=slRetryPrompts=slMarked=slLoads=0;slAuto=true;
        slReviewWork=null;slOnRelease=null;slThrowFailed=false;slFailureThrows=0;
        slLive=SaveLibrary.Decode(Payload(1),false);foreach(var p in slLive.Players){p.CurrentHp=31;p.MaxHp=80;}
        if(slFault=="cards-progress")slLive.Players[0].Deck=[new(){Id=new("CARD","FIXTURE_A")}];
        ActiveEntry=c.Commit(Save(c) with{Owner=Settings.PlayerId,Id=Guid.NewGuid().ToString("N"),Revision="",Act=slLive.CurrentActIndex+1,Floor=slLive.VisitedMapCoords.Count},SlBytes(slLive));
        AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[ActiveEntry]);SaveLibrary.Failed(null!);
        foreach(var name in new[]{"_ending","_ended"})AccessTools.Field(typeof(SaveLibrary),name).SetValue(null,false);
        var host=GameBuild.Host();var transport=new ENetHost(host);AccessTools.Field(host.GetType(),"_netHost").SetValue(host,transport);AccessTools.Field(transport.GetType(),"_isConnected").SetValue(transport,true);
        AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[host]);AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);AccessTools.PropertySetter(typeof(LanSession),"LocalId").Invoke(null,[1UL]);
        SetField("watched",host);
        AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(RunManager.Instance,[host]);AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(RunManager.Instance,[RunState.FromSerializable(slLive)]);
        foreach(ulong id in new[]{2UL,3UL}){AdmissionTransport.Register(new SlotReservations().Reserve(8100+id,id,"guest",[1],new(){ReloadVersion=3,Platform="Linux"}),AddPeer(host,id));slPeers[id]=new();}
        return VerifiedSave.Read(c,ActiveEntry,SaveLibrary.ArchiveGeneration,default).GetAwaiter().GetResult();
    }
    static void SlCheckRecovery(VerifiedSave point){
        var current=Catalog.Read(point.Entry.Id);
        Check(RunCatalog.SameRevision(current,point.Entry),"original revision not restored as resumable manifest");
        var playable=SaveLibrary.ValidateTarget(current);
        Check(playable.Bytes.SequenceEqual(point.Bytes) && SaveLibrary.Decode(playable.Bytes).Players.All(p=>p.CurrentHp>0),"original not readable/playable through production target validation");
        var working=SaveLibrary.Decode(File.ReadAllBytes(WorkingPath));
        Check(SlBytes(working).SequenceEqual(SlBytes(SaveLibrary.Decode(point.Bytes))) && !RunStorage.Slot!.HasConflict(),"native restore decoded value/lease not verified");
        Check(!QuickReload.CanRetry,"committed failure offered retry");
        Check(RunStateTrust.Keys.Contains(RunStorage.Key(working)) && Vault(Catalog).List().Any(e=>e.Name==(RunStateTrust.ProtectiveStop?"自动 · SL 中止":"自动 · 失步")),"production divergence marker/backup missing");
        Console.WriteLine("RECOVERY playabilityChecked=true reloadRestorationChecked=true: catalog payload raw bytes exact; native decode/reserialize equivalent; lease clear; production marker+backup present; retry=false");
    }
    static void SlSafetyTests(){
        SlInstall();
        Test("SL verified archive at 305s with rescan pending",c=>{
            slFault="refresh-verified";slRefresh=0;var point=SlSetup(c);
            try{
                SlPump(()=>QuickReload.StartApproved("",point));
                Console.WriteLine($"REFRESH305 scan={slRefresh!=0} kind={slFailureKind} published={slPublished} exits={slReturned}");
                Check(slRefresh!=0 && slPublished==1 && slReturned==0 && QuickReload.Completed==1 && RunStateTrust.Trusted && !QuickReload.InputIsolated,"refresh aborted verified reload");
                Check(c.ReadPayload(SaveLibrary.ActiveEntry!).Length>0 && Vault(c).List().Any(e=>Vault(c).ReadPayload(e).SequenceEqual(point.Bytes)),"missing revision or protected copy");
            } finally {AccessTools.Field(typeof(ModSyncInventory),"_latest").SetValue(null,null);PublishMods(TestCore);}
        });
        Test("SL verified environment mismatch plus all aborts lost retains original and favorite",c=>{
            slFault="publish-changed-env";var point=SlSetup(c);
            try{
                SlPump(()=>QuickReload.StartApproved("",point));
                Check(slFailureKind=="archive-validate-environment" && slPublished==0 && slReturned==1 && !QuickReload.InputIsolated && !QuickReload.Busy && !RunStateTrust.Trusted,"changed gameplay was accepted or host stranded: "+slFailureKind);
                Check(slPackets.Count(p=>p.Frame.Operation=="failed")==8 && !slPackets.Any(p=>p.Frame.Operation=="release"),"missing bounded abort drain");
                Check(c.ReadPayload(c.Read(point.Entry.Id)).SequenceEqual(point.Bytes) && Vault(c).List().Any(e=>AccessTools.Method(PluginType,"Favorite").Invoke(null,[Vault(c),e]) is true && Vault(c).ReadPayload(e).SequenceEqual(point.Bytes)),"original or favorite lost");
            } finally {PublishMods(TestCore);}
        });
        SlExitWatchdogTests();
        Test("SL same lease: 20 consecutive Crystal Sphere reloads then 20 combat/event pairs",c=>{
            slFault="ok";var point=SlSetup(c);var session=AdmissionTransport.Session;var lease=RunStorage.Slot;
            var trust=RunStateTrust.DivergenceGeneration;var vault=Vault(c);
            var requests=new HashSet<string>();var revisions=new HashSet<string>{point.Entry.Revision};
            var copies=new Dictionary<string,VerifiedSave>();
            string? previous=null;
            for(int cycle=1;cycle<=60;cycle++){
                bool combat=cycle>20 && cycle%2==1;
                int act=combat?1:3,floor=combat?14:3,hp=combat?22:31;
                // Synthetic snapshots, not a Godot scene or a playable route. A room change is
                // an ordinary native save; consecutive event loads use the last SL publication.
                if(cycle==1 || cycle>20){
                    slLive=SaveLibrary.Decode(point.Bytes);
                    slLive.CurrentActIndex=act-1;
                    slLive.VisitedMapCoords.Clear();
                    for(int row=0;row<floor;row++)slLive.VisitedMapCoords.Add(new(1,row));
                    slLive.Players[0].CurrentHp=hp;
                    slLive.EventsSeen=combat?[]:[new("EVENT","CRYSTAL_SPHERE")];
                    slLive.PreFinishedRoom=combat?
                        new(){RoomType=RoomType.Monster,EncounterId=new("ENCOUNTER","FIXTURE_FIGHT"),EncounterState=new(){["wave"]="2"}}:
                        new(){RoomType=RoomType.Event,EventId=new("EVENT","CRYSTAL_SPHERE")};
                    slOpeningKind=combat?OpeningKind.Play:OpeningKind.Outside;
                    SlPump(()=>SlWriter.SaveRun(slLive,true));
                    var checkpoint=SaveLibrary.ActiveEntry!;
                    Check(checkpoint.Id==point.Entry.Id && revisions.Add(checkpoint.Revision) && SaveLibrary.ArchiveGeneration==point.Generation &&
                        SaveLibrary.WriteVersion==point.WriteVersion+1,"room checkpoint drift at "+cycle);
                    point=VerifiedSave.Read(c,checkpoint,SaveLibrary.ArchiveGeneration,default).GetAwaiter().GetResult();
                }
                var digest=SlDigest(point.Bytes);
                slPackets.Clear();SlPump(()=>QuickReload.StartApproved("",point));
                Check(QuickReload.Completed==cycle && QuickReload.Epoch==(ulong)cycle && !QuickReload.Busy && !QuickReload.InputIsolated &&
                    slLoads==cycle && slPublished==cycle && slRestored==0 && slReturned==0 && slMarked==0 && RunStateTrust.Trusted &&
                    RunStateTrust.DivergenceGeneration==trust && session==AdmissionTransport.Session && ReferenceEquals(lease,RunStorage.Slot) &&
                    lease is {Exists:true} && !lease.HasConflict(),$"sequence cycle {cycle} failed: {QuickReload.LastFailure}");
                var commits=slPackets.Where(x=>x.Frame.Operation=="commit").ToArray();
                Check(commits.Length==2 && requests.Add(commits[0].Frame.Request) && slPeers.All(pair=>{
                    var peer=pair.Value;
                    return peer.Live.SequenceEqual(point.Bytes) && peer.State==digest &&
                        slPackets.Where(x=>x.Target==pair.Key && x.Frame.Operation is "commit" or "verify" or "release" or "complete")
                            .Select(x=>x.Frame).Where(f=>f.Request==commits[0].Frame.Request && f.Session==session && f.Epoch==(ulong)cycle &&
                                (f.Operation=="commit" || f.State==digest)).Select(f=>f.Operation).SequenceEqual(["commit","verify","release","complete"]);
                }),"stale sequence or peer state at "+cycle);
                var entry=SaveLibrary.ActiveEntry!;
                Check(RunCatalog.SameRevision(entry,c.Read(point.Entry.Id)) && revisions.Add(entry.Revision) &&
                    SaveLibrary.ArchiveGeneration==point.Generation+2 && SaveLibrary.WriteVersion==point.WriteVersion+1 && !SaveLibrary.Writing,
                    "SL publication drift at "+cycle);
                var next=VerifiedSave.Read(c,entry,SaveLibrary.ArchiveGeneration,default).GetAwaiter().GetResult();
                var saved=SaveLibrary.Decode(next.Bytes);
                Check(next.Bytes.SequenceEqual(File.ReadAllBytes(WorkingPath)) && SlDigest(next.Bytes)==digest &&
                    SaveLibrary.Decode(point.Bytes).NumReloads==cycle-1 && saved.NumReloads==cycle && slLive.NumReloads==cycle,
                    "publication/readback mismatch at "+cycle);
                Check((cycle==1 || (digest==previous)==(cycle<=20)) && entry.Act==act && entry.Floor==floor &&
                    saved.CurrentActIndex==act-1 && saved.VisitedMapCoords.Count==floor && saved.Players[0].CurrentHp==hp &&
                    (combat ? slOpeningKind==OpeningKind.Play && saved.EventsSeen.Count==0 &&
                        saved.PreFinishedRoom is {RoomType:RoomType.Monster,EncounterId.Entry:"FIXTURE_FIGHT",EventId:null} fight && fight.EncounterState!["wave"]=="2" :
                        slOpeningKind==OpeningKind.Outside && saved.EventsSeen.Single().Entry=="CRYSTAL_SPHERE" &&
                        saved.PreFinishedRoom is {RoomType:RoomType.Event,EventId.Entry:"CRYSTAL_SPHERE",EncounterId:null}),
                    "wrong event/combat state at "+cycle);
                var copy=vault.List().Single(e=>e.Name=="SL 恢复点" && !copies.ContainsKey(e.Id));
                Check(Invoke<bool>("Favorite",vault,copy) && vault.ReadPayload(copy).SequenceEqual(point.Bytes),"wrong recovery at "+cycle);
                copies.Add(copy.Id,point);previous=digest;point=next;
            }
            foreach(var (id,original) in copies){
                var copy=vault.Read(id);
                Check(Invoke<bool>("Favorite",vault,copy) && vault.ReadPayload(copy).SequenceEqual(original.Bytes),"lost earlier recovery after room changes");
            }
            Console.WriteLine($"SEQUENCE crystal=20 combatEventPairs=20 requests={requests.Count} publications={slPublished} revisions={revisions.Count} protectedCopies={copies.Count}");
        });
        foreach(var fault in new[]{"ok","drop-ready","drop-rollback","rollback-send-fault","late","missing-chunk","tamper-chunk","peer-desync","peer-changed","wrong-description","version","identity","remote-world","local-world","drop-state","partial-commit","drop-finished","native-divergence","late-identity","empty-verified","empty-finished"})
        Test("SL production host + encoded 3-endpoint protocol: "+fault,c=>{
            slFault=fault;var point=SlSetup(c);
            var beforeLease=File.ReadAllBytes(LeaseFile);var beforePair=Tree(Path.GetDirectoryName(WorkingPath)!);
            var loan=RunStorage.Slot;
            SlPump(()=>QuickReload.StartApproved("",point));
            var committed=fault is "ok" or "remote-world" or "local-world" or "drop-state" or "partial-commit" or "drop-finished" or "native-divergence" or "late-identity" or "empty-verified" or "empty-finished";
            Check(slPackets.Any(x=>x.Frame.Operation=="commit")==committed,"commit boundary: "+QuickReload.LastFailure);
            Check(slPublished==(fault is "ok" or "drop-finished" or "late-identity" or "empty-finished"?1:0),"publication gate: "+QuickReload.LastFailure);
            Check(QuickReload.Completed==(fault=="ok"?1:0),"local success mistaken for quorum: "+QuickReload.LastFailure);
            if(fault is "remote-world" or "local-world")Check(slFailureKind=="cross-endpoint" && slPackets.Count(x=>x.Frame.Operation=="review")==2 &&
                slHostReviews is [{FullQuorum:true,Dirty:false,OriginalDeadline:true}],"cross endpoint diagnosis without all-member full review");
            if(fault=="native-divergence")Check(slFailureKind=="native-desync","native divergence diagnosis lost");
            if(fault is "native-divergence" or "remote-world" or "local-world")Check(!RunStateTrust.ProtectiveStop && RunStateTrust.Warning.Contains("已失步"),"actual divergence downgraded");
            var current=c.Read(point.Entry.Id);
            if(fault=="ok")Check(current.Revision!=point.Entry.Revision && SaveLibrary.Decode(c.ReadPayload(current)).NumReloads==1,"real reload publication missing");
            else Check(RunCatalog.SameRevision(current,point.Entry) && c.ReadPayload(current).SequenceEqual(point.Bytes),"original/recovery lost");
            Check(QuickReload.CanRetry==(fault is "drop-ready" or "rollback-send-fault" or "late"),"unsafe retry or missing safe retry");
            if(committed&&fault!="ok"){
                Check(slMarked>0&&slRestored==1&&slReturned==1&&!RunStateTrust.Trusted,"committed failure did not retain recovery/untrusted path: "+QuickReload.LastFailure);
                SlCheckRecovery(point);
            }
            if(fault=="drop-rollback")Check((bool)AccessTools.Field(typeof(QuickReload),"_retryBlocked").GetValue(null)! && !QuickReload.CanRetry,"uncertain abort offered retry");
            if(fault=="ok"){
                var old=slPackets.First(x=>x.Frame.Operation=="probe").Frame;
                SlPump(()=>{SlPacket(LanSession.HostedService!,3,old with{Operation="failed",Detail="late final failure"});return Task.CompletedTask;});
                Check(!RunStateTrust.Trusted && slReturned==1,"late completion failure left host playing alone");SlCheckRecovery(point);
            }
            if(fault is "rollback-send-fault" or "drop-rollback"){
                Check(ReferenceEquals(loan,RunStorage.Slot) && loan is {Exists:true} && !loan.HasConflict() &&
                    File.ReadAllBytes(LeaseFile).SequenceEqual(beforeLease) && Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(beforePair),
                    "rollback touched working pair or lease");
            }
            if(fault=="rollback-send-fault"){
                Check(slPackets.Count(p=>p.Target==2 && p.Frame.Operation=="rollback")==2 &&
                      slPackets.Count(p=>p.Target==3 && p.Frame.Operation=="rollback")==1 &&
                      slLoads==0 && slRestored==0 && slReturned==0 && slRetryPrompts==1,"failed rollback send skipped another seat or touched the world");
            }
            if(fault is "late" or "rollback-send-fault"){
                var old=slPackets.First(x=>x.Frame.Operation=="probe").Frame;
                slFault="ok";slAuto=false;
                SlPacket(LanSession.HostedService!,3,old with{Operation="ready"});Check(!QuickReload.Busy,"late reply resurrected attempt");
                slAuto=true;SlPump(()=>QuickReload.StartApproved("",point));
                var fresh=slPackets.Last(x=>x.Frame.Operation=="probe").Frame;Check(old.Request!=fresh.Request && fresh.Index>old.Index && QuickReload.Completed==1,"retry reused authorization/request");
                if(fault=="rollback-send-fault"){
                    var head=c.Read(point.Entry.Id);
                    Check(head.Revision!=point.Entry.Revision && slPublished==1 && slLoads==1 && QuickReload.Epoch==1 && !QuickReload.InputIsolated &&
                          ReferenceEquals(loan,RunStorage.Slot) && loan is {Exists:true} && !loan.HasConflict() &&
                          c.ReadPayload(head).SequenceEqual(File.ReadAllBytes(WorkingPath)) && Vault(c).List().Any(e=>Vault(c).ReadPayload(e).SequenceEqual(point.Bytes)),
                          "fresh reload did not publish a single healthy revision or lost the recovery copy");
                    Console.WriteLine("ROLLBACK leaseAndPairUnchanged=true freshRequest=true published=1 workingMatches=true recoveryCopy=true");
                }
            }
            Console.WriteLine($"OBS {fault}: realPublish={slPublished} reloads={slLoads} realRestore={slRestored} return={slReturned} retryPrompt={slRetryPrompts} frames={slPackets.Count}");
        });
        foreach(var fault in new[]{"opening-hooks","opening-delayed","opening-transient","opening-choice","opening-stuck","late-world","verify-world","publish-world"})
        Test("SL opening barrier and post-verify drift: "+fault,c=>{
            slFault=fault;var point=SlSetup(c);SlPump(()=>QuickReload.StartApproved("",point));
            if(fault.StartsWith("opening-") && fault!="opening-stuck"){
                Check(QuickReload.Completed==1 && slPublished==1 && slRestored==0 && RunStateTrust.Trusted,"opening never settled: "+QuickReload.LastFailure);
            }else{
                Check(QuickReload.Completed==0 && slRestored==1 && !RunStateTrust.Trusted,"bad final barrier accepted");
                if(fault=="opening-stuck")Check(slPublished==0 && !slPackets.Any(x=>x.Frame.Operation=="inspect"),"inspected during opening");
                else if(fault=="late-world")Check(slPublished==1 && (QuickReload.LastFailure?.Contains("核验后阶段")==true || QuickReload.LastFailure?.Contains("最终回执期间")==true),"late drift misdiagnosed: "+QuickReload.LastFailure);
                else Check(slPublished==0,"published a drifting world");
                SlCheckRecovery(point);
                Check(slFailureKind==(fault=="opening-stuck"?"timeout":"postverify-change"),"drift/timeout diagnosis lost: "+slFailureKind);
            }
            Console.WriteLine("DIAGNOSTIC "+fault+": category="+slFailureKind+" bounded=true sensitive-state-omitted=true");
        });
        Test("SL 100 successive host reloads, one room and lease",c=>{
            slFault="ok";var point=SlSetup(c);var room=AdmissionTransport.Session;var lease=RunStorage.Slot;
            var requests=new HashSet<string>();var revisions=new HashSet<string>{point.Entry.Revision};
            for(int cycle=1;cycle<=100;cycle++){
                slPackets.Clear();
                SlPump(()=>QuickReload.StartApproved("",point));
                Check(QuickReload.Completed==cycle && QuickReload.Epoch==(ulong)cycle && !QuickReload.Busy && !QuickReload.InputIsolated &&
                    slLoads==cycle && slPublished==cycle && slRestored==0 && slReturned==0 && RunStateTrust.Trusted,
                    $"SL cycle {cycle} failed: {QuickReload.LastFailure}");
                var commits=slPackets.Where(x=>x.Frame.Operation=="commit").ToArray();
                Check(commits.Length==2 && commits.Select(x=>x.Target).Order().SequenceEqual(new ulong[]{2,3}) &&
                    commits.All(x=>x.Frame.Epoch==(ulong)cycle && x.Frame.Session==room && x.Frame.Request==commits[0].Frame.Request) &&
                    requests.Add(commits[0].Frame.Request),"duplicate or stale commit at cycle "+cycle);
                var live=SaveLibrary.ActiveEntry!;
                Check(RunCatalog.SameRevision(live,c.Read(point.Entry.Id)) && revisions.Add(live.Revision) &&
                    ReferenceEquals(lease,RunStorage.Slot) && lease!=null && !lease.HasConflict(),"archive or lease drift at cycle "+cycle);
                point=VerifiedSave.Read(c,live,SaveLibrary.ArchiveGeneration,default).GetAwaiter().GetResult();
                Check(SaveLibrary.Decode(point.Bytes).NumReloads==cycle,"reload count at cycle "+cycle);
            }
            Console.WriteLine($"SOAK same room: unique requests={requests.Count} loads={slLoads} publications={slPublished} restores={slRestored} exits={slReturned}");
        });
        foreach(var cancelMode in new[]{"ok","late-cancel-throw"})
        Test("SL encoded previous-commit failure during next host preflight: "+cancelMode,c=>{
            slFault="ok";var point=SlSetup(c);SlPump(()=>QuickReload.StartApproved("",point));
            var old=slPackets.First(x=>x.Frame.Operation=="probe").Frame;
            var next=VerifiedSave.Read(c,SaveLibrary.ActiveEntry!,SaveLibrary.ArchiveGeneration,default).GetAwaiter().GetResult();
            slFault=cancelMode;slLateFailure=old;
            SlPump(()=>QuickReload.StartApproved("",next));
            Check(slPackets.Any(x=>x.Frame.Operation=="probe"&&x.Frame.Epoch==2) &&
                !slPackets.Any(x=>x.Frame.Operation=="commit"&&x.Frame.Epoch==2),"late failure did not retire next preflight");
            Check(slReturned==1 && !RunStateTrust.Trusted && slPublished==1,"old failure ignored during new preflight");SlCheckRecovery(point);
            foreach(var f in slPackets.Where(x=>x.Frame.Operation=="probe"&&x.Frame.Epoch==2).ToArray())SlPacket(LanSession.HostedService!,3,f.Frame with{Operation="failed"});
            Check(!QuickReload.Busy && slReturned==1,"cancelled next request revived");
        });
        foreach(var change in new[]{"slot-main","slot-backup","new-head","corrupt-original","waiting-session","waiting-epoch"})
        Test("SL post-publication recovery remains fail-closed: "+change,c=>{
            slFault="ok";var point=SlSetup(c);SlPump(()=>QuickReload.StartApproved("",point));
            var old=slPackets.First(x=>x.Frame.Operation=="probe").Frame;
            if(change.StartsWith("slot-"))File.WriteAllBytes(WorkingPath+(change=="slot-backup"?".backup":""),unknown);
            if(change=="new-head")Save(c,7,SaveLibrary.ActiveEntry!);
            if(change=="corrupt-original")File.WriteAllBytes(FileAt(c,point.Entry,"native-run.save"),unknown);
            var before=Tree(Path.Combine(c.RootPath,point.Entry.Id));
            var workBefore=Tree(Path.GetDirectoryName(WorkingPath)!);
            var recovery=Vault(c).List().Single(e=>e.Name=="SL 恢复点");
            var copyBefore=Tree(Path.Combine(Vault(c).RootPath,recovery.Id));
            SlPump(()=>{
                var gate=new TaskCompletionSource();
                if(change.StartsWith("waiting-"))AccessTools.PropertySetter(typeof(SaveManager),"CurrentRunSaveTask").Invoke(SaveManager.Instance,[gate.Task]);
                SlPacket(LanSession.HostedService!,3,old with{Operation="failed"});
                if(change.StartsWith("waiting-")){
                    var owner=SlAttempt;var packets=slPackets.Count;
                    for(int i=0;i<3;i++){
                        slNow+=60000;QuickReload.Tick();QuickReload.Cancel();QuickReload.OnBackgrounded();
                        Check(QuickReload.StartApproved("",point).IsCompletedSuccessfully && ReferenceEquals(owner,SlAttempt) && QuickReload.InputIsolated &&
                            !QuickReload.OpeningOwned && slMaskVisible && !QuickReload.CanRetry && slRetryPrompts==0 && slPackets.Count==packets &&
                            slLoads==1 && slRestored==0 && slReturned==0,"pending restore released the world or allowed a second attempt");
                    }
                    Check(slProgress.Contains("存档处理超时"),"pending restore timeout was invisible");
                    Console.WriteLine($"PENDING-RESTORE {change}: watchdogTicks=3 simulatedMs=180000 reentryBlocked=true exits={slReturned}");
                    if(change=="waiting-session")AdmissionTransport.Reset();
                    else AccessTools.PropertySetter(typeof(QuickReload),"Epoch").Invoke(null,[QuickReload.Epoch+1]);
                    gate.SetResult();
                }
                return Task.CompletedTask;
            });
            AccessTools.PropertySetter(typeof(SaveManager),"CurrentRunSaveTask").Invoke(SaveManager.Instance,[null]);
            Check(slRestored==0 && slReturned==1 && !QuickReload.CanRetry && !RunStateTrust.Trusted,"failed restore stranded world or offered retry");
            Check(Tree(Path.Combine(c.RootPath,point.Entry.Id)).SequenceEqual(before) && Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(workBefore) &&
                Tree(Path.Combine(Vault(c).RootPath,recovery.Id)).SequenceEqual(copyBefore),"recovery bypassed slot/revision/session checks");
            var marked=RunStateTrust.Keys.Contains(RunStorage.Key(slLive));var backedUp=Vault(c).List().Any(e=>e.Name=="自动 · SL 中止");
            // A foreign manifest can prevent journaling the stale ActiveEntry. FailReload still distrusts it.
            Check(marked==(change!="new-head") && backedUp==(change!="new-head"),"unexpected production divergence journal/backup result");
            Console.WriteLine($"RECOVERY-REFUSED {change}: original branch+working pair+independent copy unchanged (not entire catalog); productionMarker={marked} automaticDesyncBackup={backedUp}; native restore=0; return=1; retry=false");
        });
        Test("safe retry button is one-shot, uses fresh checks and rejects changed room/revision",c=>{
            Hooks.Patch(AccessTools.Method(PluginType,"RequestReload"),prefix:new HarmonyMethod(typeof(Tests),nameof(SlRequestRetry)));
            foreach(var change in new[]{"none","room","revision"}){
                slFault="drop-ready";slRetryPoint=SlSetup(c);slRetried=null;slRetryRequests=0;
                SlPump(()=>QuickReload.StartApproved("",slRetryPoint));Check(QuickReload.CanRetry,"no safe retry");
                slFault="ok";
                if(change=="room")AdmissionTransport.Reset();
                if(change=="revision")AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[ActiveEntry with{Revision=Guid.NewGuid().ToString("N")}]);
                SlPump(()=>{QuickReload.Retry();return slRetried??Task.CompletedTask;});QuickReload.Retry();
                Check(slRetryRequests==(change=="none"?1:0)&&QuickReload.Completed==(change=="none"?1:0),"stale/replayed retry button");
            }
        });
        Test("actual state projection: clocks/platform/order excluded; roles, health, gold, seed, RNG, map and combat differ",c=>{
            byte[] Bytes(System.Text.Json.Nodes.JsonNode n)=>System.Text.Encoding.UTF8.GetBytes(n.ToJsonString());
            var original=System.Text.Json.Nodes.JsonNode.Parse("{\"players\":[{\"net_id\":1,\"character\":\"A\",\"current_hp\":30,\"gold\":4},{\"net_id\":2,\"character\":\"B\"}],\"rng\":{\"seed\":\"FIXTURE\",\"counter\":3},\"visited_map_coords\":[1,2],\"save_time\":1,\"run_time\":1,\"platform_type\":\"none\"}")!;
            string Digest(System.Text.Json.Nodes.JsonNode n,byte[]? combat=null)=>ReloadStateCheck.Digest(Bytes(n),combat??[1],"room");
            var expected=Digest(original);var local=original.DeepClone();local["save_time"]=99;local["run_time"]=42;local["platform_type"]="steam";
            var players=local["players"]!.AsArray();var first=players[0]!.DeepClone();players.RemoveAt(0);players.Add(first);
            Check(Digest(local)==expected,"local-only metadata/order mistaken for divergence");
            foreach(var field in new[]{"current_hp","gold","character","net_id"}){var changed=original.DeepClone();changed["players"]![0]![field]=999;Check(Digest(changed)!=expected,"ignored player "+field);}
            foreach(var field in new[]{"seed","counter"}){var changed=original.DeepClone();changed["rng"]![field]=999;Check(Digest(changed)!=expected,"ignored RNG "+field);}
            local=original.DeepClone();local["visited_map_coords"]![0]=9;Check(Digest(local)!=expected&&Digest(original,[2])!=expected,"ignored map/combat");
        });
        SlOpeningProductionTests();
        Test("SL publication guard after verified is protective, not checksum divergence",c=>{
            slFault="publish-capture";var point=SlSetup(c);
            SlPump(()=>QuickReload.StartApproved("",point));
            Check(slLoads==1 && slPublished==0 && slReturned==1 && slRestored==1 && !QuickReload.CanRetry && !RunStateTrust.Trusted &&
                slPackets.Count(x=>x.Frame.Operation=="verify")==2 && !slPackets.Any(x=>x.Frame.Operation=="release"),"publication did not stop safely");
            Check(c.ReadPayload(c.Read(point.Entry.Id)).SequenceEqual(point.Bytes) && RunStateTrust.Keys.Contains(RunStorage.Key(slLive)),"missing protected original");
            var backups=Vault(c).List();
            Console.WriteLine($"GUARD-PROBE kind={slFailureKind} restored={slRestored} protectedBackup={backups.Any(e=>e.Name=="自动 · SL 中止")} mislabelled={backups.Any(e=>e.Name=="自动 · 失步")}");
            Check(slFailureKind=="archive-validate-write-version" && backups.Any(e=>e.Name=="自动 · SL 中止") && !backups.Any(e=>e.Name=="自动 · 失步"),"verified archive refusal lost cause or reported as actual divergence");
            var failures=slPackets.Where(x=>x.Frame.Operation=="failed").ToArray();
            Check(failures.All(x=>x.Frame.Detail=="SL 未完成，已停止本次重载。") && failures.Count(x=>x.Target==2)==1 && failures.Count(x=>x.Target==3)==2,"lost abort not selectively retried");
        });
        Test("SL identity replacement during final snapshot cannot publish even transiently",c=>{
            slFault="publish-roster";slReplaceOnSnapshot=0;var point=SlSetup(c);
            SlPump(()=>QuickReload.StartApproved("",point));
            Console.WriteLine($"ROSTER boundary={slReplaceOnSnapshot} returned={slReturned} restored={slRestored} published={slPublished} identity={QuickReload.LastFailure?.Contains("身份")}");
            Check(slReplaceOnSnapshot==2 && QuickReload.LastFailure?.Contains("身份")==true && slReturned==1 && slRestored==1 && !RunStateTrust.Trusted && !QuickReload.CanRetry,"roster change did not protect the world");
            SlCheckRecovery(point);SlReadRecovery(c,point);
            Console.WriteLine($"ROSTER-PROBE kind={slFailureKind} transientPublications={slPublished} restored={slRestored}");
            Check(slPublished==0 && !slPackets.Any(x=>x.Frame.Operation=="release"),"changed identity reached publication before rollback");
        });
        Test("SL retired preview cannot strand or erase a replacement decision",c=>{
            var field=AccessTools.Field(PluginType,"decision");
            object NewDecision()=>Activator.CreateInstance(field.FieldType,nonPublic:true)!;
            var first=NewDecision();var replacement=NewDecision();
            var stop=(CancellationTokenSource)AccessTools.Field(field.FieldType,"Stop").GetValue(first)!;
            using var callback=stop.Token.Register(()=>{
                field.SetValue(null,replacement);
                throw new IOException("fixture retired preview");
            });
            try{
                field.SetValue(null,first);Invoke("NewSession");
                Check(stop.IsCancellationRequested && ReferenceEquals(field.GetValue(null),replacement),"replacement decision lost");
            }finally{
                field.SetValue(null,null);Invoke("FinishDecision",first);Invoke("FinishDecision",replacement);
            }
        });
        SlReviewTests();
        SlClientTests();
        SlExpiredClientTests();
        SlLateExitTest();
        SlConfirmationTests();
    }
    static void SlDrain(Action action,Func<bool> done){
        var prior=SynchronizationContext.Current;using var pump=new MainThreadPump();SynchronizationContext.SetSynchronizationContext(pump);
        try{action();var until=Environment.TickCount64+3000;while(!done()){Check(Environment.TickCount64<until,"client fixture stalled");pump.Next()?.Invoke();}}
        finally{SynchronizationContext.SetSynchronizationContext(prior);}
    }
    static bool SlConnected(ref bool __result){__result=true;return false;}
    static void SlClientTests(){
        foreach(var mode in new[]{"lost-abort","delayed-abort","rollback-late","blocked","trusted","desync","unverified","mismatch","complete","diverge-state","diverge-verified","diverge-finished","overlap","overlap-switch","overlap-end","rollback-end","trust-switch","opening-hooks","opening-delayed","opening-choice","phase-timeout","late-inspect","duplicate-commit","cancel-pending-prepare"})
        Test("SL production client route: "+mode,c=>{
            slFault="ok";var point=SlSetup(c);var (client,f)=SlNewClient(point);
            int inspection=1;
            void From(ReloadFrame frame,ulong sender=1)=>SlPacket(client,sender,frame.Operation is "inspect" or "review" or "verify" or "release" or "complete"?frame with{Detail=inspection.ToString()}:frame);
            From(f,2);From(f with{Session=Guid.NewGuid().ToString("N")});Check(!QuickReload.Busy&&slPackets.Count==0,"forged host/room");
            if(mode=="blocked")slBlock="原版正在保存，请稍候再SL。";
            if(mode=="desync")AccessTools.PropertySetter(typeof(RunStateTrust),"Trusted").Invoke(null,[false]);
            From(f);
            if(mode=="blocked"){Check(!QuickReload.Busy && slPackets.Single().Frame.Operation=="failed","blocked client claimed available");return;}
            Check(QuickReload.Busy && slPackets.Single().Frame.Detail==(mode=="desync"?"desync":"trusted"),"client sent host's status instead of own");
            if(mode is "trusted" or "desync"){From(f with{Operation="rollback"});return;}
            void EndOnCancel(ReloadFrame message){
                var stop=(CancellationTokenSource)SlField("Stop")!;
                var sent=slPackets.Count;bool ended=false;
                using var close=stop.Token.Register(()=>{
                    AccessTools.Method(typeof(LanSession),"End").Invoke(null,null);ended=true;
                });
                From(message);
                // Model the native world leaving without starting another LAN session.
                AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(RunManager.Instance,[null]);
                for(int i=0;i<3;i++){slNow+=60000;QuickReload.Tick();}
                bool idle=true;try{RunStorage.RequireIdle();}catch(InvalidOperationException){idle=false;}
                Console.WriteLine($"END-ONLY {mode} ended={ended} busy={QuickReload.Busy} idle={idle} mask={slMaskVisible} packets={slPackets.Count-sent} slotFree={RunStorage.Slot==null}");
                Check(ended && !LanSession.Active && !QuickReload.Busy && idle && !slMaskVisible &&
                    !QuickReload.CanRetry && slPackets.Count==sent && RunStorage.Slot==null && slReturned==0,
                    "disconnected preflight stranded after "+mode);
            }
            if(mode=="rollback-end"){EndOnCancel(f with{Operation="rollback"});return;}
            if(mode=="rollback-late"){
                From(f with{Operation="rollback",Session="prior-room"});From(f with{Operation="rollback"},2);
                From(f with{Operation="rollback",Digest="wrong"});Check(QuickReload.Busy && slPackets.Count==1,"mismatched rollback retired attempt or received ACK");
                From(f with{Operation="rollback"});Check(!QuickReload.Busy&&slPackets.Last().Frame.Operation=="rolled-back","rollback did not retire");
                From(f with{Operation="rollback"});Check(slPackets.Count(p=>p.Frame.Operation=="rolled-back")==2,"duplicate rollback did not replace missing receipt");
                foreach(var op in new[]{"probe","begin","commit","complete"})From(f with{Operation=op});
                Check(!QuickReload.Busy&&slLoads==0,"late aborted request revived");
                var next=f with{Index=2,Request=Guid.NewGuid().ToString("N")};From(next);Check(QuickReload.Busy,"fresh retry refused");
                From(f with{Operation="rollback"});Check(QuickReload.Busy,"old rollback killed new request");From(next with{Operation="rollback"});return;
            }
            From(f with{Operation="begin"});From(f with{Operation="chunk",Data=point.Bytes,Index=0});
            if(mode=="cancel-pending-prepare"){
                SlPump(async ()=>{
                    TaskCompletionSource ready=new(),resume=new();slVerifierGate=(ready,resume);
                    try{
                        var old=SlAttempt!;From(f with{Operation="prepare"});var preparing=slTasks[^1];
                        await SlUntil(()=>ready.Task.IsCompleted); // real hash succeeded; delivery of its bytes is held
                        QuickReload.Cancel();From(f with{Operation="rollback"});
                        Check(!preparing.IsCompleted && !QuickReload.Busy && slPackets.Last().Frame.Operation=="rolled-back","verifier was not retired while suspended");
                        var next=f with{Index=f.Index+1,Request=Guid.NewGuid().ToString("N")};From(next);
                        var current=SlAttempt;var sent=slPackets.Count;resume.SetResult();await preparing;
                        bool untouched=current!=null && !ReferenceEquals(old,current) && ReferenceEquals(current,SlAttempt) &&
                            AccessTools.Field(old.GetType(),"Save").GetValue(old)==null && SlField("Save")==null &&
                            slPackets.Count==sent && QuickReload.LastFailure==null && slLoads==0 && slReturned==0;
                        From(next with{Operation="rollback"});Check(untouched,"late verified bytes from canceled request affected fresh preflight");
                    }finally{slVerifierGate=null;resume.TrySetResult();}
                });return;
            }
            SlDrain(()=>From(f with{Operation="prepare"}),()=>slPackets.Any(x=>x.Frame.Operation=="ready"));
            From(f with{Operation="check"});
            if(mode=="duplicate-commit"){
                SlPump(()=>{From(f with{Operation="commit"});From(f with{Operation="commit"});return Task.CompletedTask;});
                Check(slPackets.Count(x=>x.Frame.Operation=="armed")==1 && slLoads==1 && slReturned==1 && slPublished==0 &&
                    QuickReload.Completed==0 && !QuickReload.CanRetry && slRetryPrompts==0 && !RunStateTrust.Trusted,"duplicate commit reloaded or escaped failure");return;
            }
            if(mode.StartsWith("opening-"))slFault=mode;
            if(mode=="phase-timeout")slFault="opening-stuck";
            SlDrain(()=>{From(f with{Operation="commit"});From(f with{Operation="setup"});From(f with{Operation="load"});},()=>mode=="phase-timeout"?!QuickReload.Busy:slPackets.Any(x=>x.Frame.Operation=="loaded"));
            if(mode=="phase-timeout"){
                Check(!slPackets.Any(x=>x.Frame.Operation is "loaded" or "state" or "verified") && slReturned==1 && !RunStateTrust.Trusted,"client opening timeout acknowledged readiness");return;
            }
            Check(QuickReload.Completed==0&&QuickReload.Busy,"client assumed loaded equals all-endpoint success");
            void Diverge(string op,string reply,string state){
                var unchanged=SlDigest(SlBytes(slLive));var before=slPackets.Count;
                RunStateTrust.Mark();Check(SlDigest(SlBytes(slLive))==unchanged,"client divergence fixture changed snapshot");
                From(f with{Operation=op,State=state});
                Check(!slPackets.Skip(before).Any(x=>x.Frame.Operation==reply) && slPackets.Skip(before).Any(x=>x.Frame.Operation=="failed"),"new client divergence acknowledged "+reply);
                Check(QuickReload.Completed==0 && !RunStateTrust.Trusted && !QuickReload.CanRetry && slReturned==1,"diverged client locally succeeded");
                Console.WriteLine($"CLIENT-ONLY divergence before {reply}: digest unchanged, success receipt absent, failed sent, return=1");
            }
            if(mode=="diverge-state"){Diverge("inspect","state","");return;}
            SlDrain(()=>From(f with{Operation="inspect"}),()=>slPackets.Any(x=>x.Frame.Operation=="state"));var report=slPackets.Last().Frame;Check(report.Operation=="state"&&report.State==SlDigest(point.Bytes),"actual client report missing");
            if(mode=="late-inspect"){
                var old=report.State;slLive.Players[0].CurrentHp++;SlCall("ObserveCandidate",SlAttempt);
                Check(slPackets.Last().Frame.Detail=="wait:1" && slPackets.Last().Frame.State=="","no encoded preverify invalidation");
                inspection=2;
                SlDrain(()=>From(f with{Operation="inspect"}),()=>slPackets.Any(x=>x.Frame.Operation=="state"&&x.Frame.Detail=="2"));
                report=slPackets.Last().Frame;Check(report.State!=old && QuickReload.Completed==0 && !slPackets.Any(x=>x.Frame.Operation=="verified"),"rewrote verified state or skipped stability");
            }
            SlDrain(()=>From(f with{Operation="review"}),()=>slPackets.Any(x=>x.Frame.Operation=="reviewed"&&x.Frame.Detail==inspection.ToString()));
            if(mode=="trust-switch"){
                var field=AccessTools.Field(PluginType,"decision");var op=Activator.CreateInstance(field.FieldType,true)!;
                var stop=(CancellationTokenSource)AccessTools.Field(field.FieldType,"Stop").GetValue(op)!;
                var oldWait=QuickReload.GameWaitToken;CancellationToken replacement=default;
                bool entered=false;int backups=-1;var status=AccessTools.Field(PluginType,"status");
                using var swap=stop.Token.Register(()=>{
                    // Execute the real old End and the same trust/SL resets as Begin, without native UI.
                    AccessTools.Method(typeof(LanSession),"End").Invoke(null,null);
                    SlSetup(c);AdmissionTransport.AcceptHost(f.Session);
                    replacement=QuickReload.GameWaitToken;backups=Vault(c).List().Count();entered=true;
                });
                try{
                    field.SetValue(null,op);From(f with{Operation="failed"});
                    bool intact=entered && oldWait.IsCancellationRequested && !replacement.IsCancellationRequested && replacement==QuickReload.GameWaitToken;
                    bool quiet=(string?)status.GetValue(null)=="";
                    Console.WriteLine($"TRUST-SWITCH entered={entered} trusted={RunStateTrust.Trusted} waitsIntact={intact} quiet={quiet} backupsAdded={Vault(c).List().Count()-backups}");
                    Check(intact && RunStateTrust.Trusted && !RunStateTrust.ProtectiveStop && quiet && Vault(c).List().Count()==backups &&
                        LanSession.Active && !QuickReload.Busy && slReturned==0,"old committed failure contaminated new session");
                }finally{Invoke("FinishDecision",op);}
                return;
            }
            if(mode is "lost-abort" or "delayed-abort"){
                From(f with{Operation="verify",State=report.State});
                Check(QuickReload.InputIsolated && slPackets.Any(p=>p.Frame.Operation=="verified"),"missing verified barrier");
                var bytes=c.ReadPayload(point.Entry);var abort=f with{Operation="failed"};
                if(mode=="lost-abort"){slNow+=31000;QuickReload.Tick();}
                else {slNow+=15000;From(abort);}
                Check(!QuickReload.Busy && !QuickReload.InputIsolated && slReturned==1,"client needed a late packet for recovery");
                Check(mode=="lost-abort" ? !slPackets.Any(p=>p.Frame.Operation=="failed-ack") : slPackets.Count(p=>p.Frame.Operation=="failed-ack")==1,"missing or forged abort receipt");
                From(abort);From(abort);
                Check(slReturned==1 && !QuickReload.Busy && !QuickReload.InputIsolated && !RunStateTrust.Trusted && QuickReload.Completed==0 && c.ReadPayload(point.Entry).SequenceEqual(bytes),"client stranded or duplicate exit after "+mode);
                return;
            }
            if(mode=="diverge-verified"){Diverge("verify","verified",report.State);return;}
            if(mode=="diverge-finished"){From(f with{Operation="verify",State=report.State});Diverge("release","finished",report.State);return;}
            if(mode=="unverified")From(f with{Operation="release",State=report.State});
            else if(mode=="mismatch"){slLive.Players[0].CurrentHp++;From(f with{Operation="verify",State=report.State});}
            else{
                From(f with{Operation="verify",State=report.State});From(f with{Operation="release",State=report.State});
                Check(QuickReload.Busy&&QuickReload.Completed==0,"release assumed host got every receipt");
                From(f with{Operation="complete",State=report.State});Check(!QuickReload.Busy&&QuickReload.Completed==1,"verified completion failed");
                if(mode is "overlap" or "overlap-switch" or "overlap-end"){
                    var next=f with{Request=Guid.NewGuid().ToString("N"),Index=2,Epoch=2};From(next);Check(QuickReload.Busy,"next client preflight not started");
                    From(f with{Operation="failed",Digest=new string('B',64)});Check(QuickReload.Busy&&RunStateTrust.Trusted,"tampered old failure killed next attempt");
                    if(mode=="overlap-end"){EndOnCancel(f with{Operation="failed"});return;}
                    if(mode=="overlap-switch"){
                        var stop=(CancellationTokenSource)SlField("Stop")!;
                        var waits=QuickReload.GameWaitToken;
                        using var waitFault=waits.Register(()=>throw new IOException("fixture retired wait"));
                        object? fresh=null;
                        using var swap=stop.Token.Register(()=>{
                            QuickReload.Reset();AdmissionTransport.Reset();
                            var (other,probe)=SlNewClient(point);
                            SlPacket(other,1,probe);fresh=SlAttempt;
                        });
                        From(f with{Operation="failed"});
                        Check(waits.IsCancellationRequested && !QuickReload.GameWaitToken.IsCancellationRequested &&
                            fresh!=null && ReferenceEquals(fresh,SlAttempt) && QuickReload.Busy && QuickReload.Epoch==0 &&
                            !QuickReload.InputIsolated && RunStateTrust.Trusted && slReturned==0 &&
                            !slPackets.Any(p=>p.Frame.Operation=="failed-ack"),"late failure crossed client replacement");
                        QuickReload.Reset();return;
                    }
                    From(f with{Operation="failed"});Check(!QuickReload.Busy&&!RunStateTrust.Trusted&&slReturned==1,"previous failure ignored in next client preflight");
                    From(next with{Operation="commit"});From(next with{Operation="failed"});Check(!QuickReload.Busy&&slReturned==1,"aborted next client request revived");return;
                }
                From(f with{Operation="failed"});Check(!RunStateTrust.Trusted&&slReturned==1,"late host failure lost client recovery");return;
            }
            Check(QuickReload.Completed==0&&!RunStateTrust.Trusted&&slReturned==1,"local-only/mutated state passed");
        });
        QuickReload.Reset();
    }
    static void SlExpiredClientTests(){
        Test("SL client rejects expired-begin/prepare/commit/setup/load before renewal",c=>{
            var violations=new List<string>();
            foreach(var op in new[]{"begin","prepare","commit","setup","load"}){
                slFault="ok";var point=SlSetup(c);var (client,f)=SlNewClient(point);
                SlPump(async ()=>{
                    void From(string phase)=>SlPacket(client,1,f with{Operation=phase});
                    bool Sent(string phase)=>slPackets.Any(x=>x.Frame.Operation==phase);
                    From("probe");
                    if(op!="begin"){From("begin");SlPacket(client,1,f with{Operation="chunk",Data=point.Bytes,Index=0});}
                    var committed=op is "commit" or "setup" or "load";
                    if(committed){From("prepare");await SlUntil(()=>Sent("ready"));From("check");}
                    if(op is "setup" or "load")From("commit");
                    if(op=="load"){From("setup");await SlUntil(()=>Sent("built"));}
                    var owner=SlAttempt!;var field=AccessTools.Field(owner.GetType(),"Deadline");
                    var prior=(ulong)field.GetValue(owner)!;var first=slPackets.Count;
                    slNow=prior+1;From(op); // deliver between watchdog ticks
                    var after=(ulong)field.GetValue(owner)!;
                    bool timeout=slPackets.Skip(first).Select(x=>x.Frame).ToArray() is [{Operation:"failed",State:"timeout"}];
                    Console.WriteLine($"EXPIRED {op}: priorDeadline={prior} after={after} timedOut={timeout} loads={slLoads} returns={slReturned}");
                    if(after!=prior || !timeout || slLoads!=(op is "setup" or "load"?1:0) || slReturned!=(committed?1:0) ||
                        QuickReload.Busy || QuickReload.Completed!=0 || QuickReload.CanRetry || slRetryPrompts!=0 || RunStateTrust.Trusted==committed ||
                        Sent("loaded") || Sent("verified") || Sent("finished"))violations.Add("expired-"+op);
                    if(QuickReload.Busy)From("failed"); // drain a faulty path only after recording the outcome
                });
            }
            Check(violations.Count==0,"late packets crossed the prior deadline or wrong failure boundary: "+string.Join(", ",violations));
        });
    }
    static readonly HashSet<Godot.Key> slKeys=[];
    static bool slTyping,slNativeConflict;
    static bool SlKey(Godot.Key __0,ref bool __result){__result=slKeys.Contains(__0);return false;}
    static int focusQueries;
    static bool SlTyping(ref bool __result){focusQueries++;__result=slTyping;return false;}
    static bool SlConflict(ref bool __result){__result=slNativeConflict;return false;}
    static void SlShortcutTests(){
        Test("restart bindings defaults, normalized conflicts, invalid text and temporary settings roundtrip",c=>{
            var settings=new LanSettings();Check(settings.SameRestartHotkey=="off"&&settings.RandomRestartHotkey=="off","destructive default binding");
            foreach(var values in new[]{new[]{"Ctrl+F8","ctrl+f8","off"},new[]{"off","Shift+F9","shift+f9"},new[]{"off","Alt+F4","off"},new[]{"off","", "off"}})
                Fails<InvalidDataException>(()=>ReloadShortcut.ValidateSet(values));
            settings.SameRestartHotkey="Shift+F9";settings.RandomRestartHotkey="Alt+F10";
            var store=new SettingsStore(Path.Combine(c.RootPath,"settings.json"));store.Save(settings);var copy=store.Load();
            Check(copy.SameRestartHotkey==settings.SameRestartHotkey&&copy.RandomRestartHotkey==settings.RandomRestartHotkey,"binding persistence");
        });
        Hooks.Patch(AccessTools.Method(typeof(Godot.Input),"IsPhysicalKeyPressed"),prefix:new HarmonyMethod(typeof(Tests),nameof(SlKey)));
        Hooks.Patch(AccessTools.Method(typeof(ReloadUi),"IsTyping"),prefix:new HarmonyMethod(typeof(Tests),nameof(SlTyping)));
        Hooks.Patch(AccessTools.Method(typeof(ReloadUi),"NativeConflict"),prefix:new HarmonyMethod(typeof(Tests),nameof(SlConflict)));
        Test("main-menu hotkey polling in empty temporary directory does not load/create settings",c=>{
            var settings=AccessTools.Field(typeof(LanSession),"_settings");var store=AccessTools.Field(typeof(LanSession),"_store");
            var oldSettings=settings.GetValue(null);var oldStore=store.GetValue(null);
            AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[false]);
            AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(RunManager.Instance,[null]);
            settings.SetValue(null,null);store.SetValue(null,new SettingsStore(Path.Combine(c.RootPath,"settings.json")));
            try{
                for(int i=0;i<240;i++)ReloadUi.CheckHotkey();
                Check(settings.GetValue(null)==null && !Directory.EnumerateFileSystemEntries(c.RootPath).Any(),"idle menu initialized or persisted configuration");
                Console.WriteLine("HOTKEY menu polls=240 settingsLoaded=false filesCreated=0");
            }finally{settings.SetValue(null,oldSettings);store.SetValue(null,oldStore);}
        });
        AccessTools.Field(typeof(LanSession),"_settings").SetValue(null,Settings);
        AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[Blank<NetHostGameService>()]);
        foreach(bool random in new[]{false,true})Test("actual polled "+(random?"random":"same")+" restart: latch, typing, conflict, confirmation and backup",c=>{
            Invoke("NewSession");ActiveEntry=Save(c);Trusted=true;answer=null;confirms=exits=writes=0;notice=null;slTyping=slNativeConflict=false;slKeys.Clear();
            Settings.SameRestartHotkey="Shift+F9";Settings.RandomRestartHotkey="Shift+F10";SetField("options",Invoke<object>("ParseOptions","{\"AllowPeerReload\":true}"));
            var key=random?Godot.Key.F10:Godot.Key.F9;
            void Down(){slKeys.Add(Godot.Key.Shift);slKeys.Add(key);ReloadUi.CheckHotkey();}
            void Up(){slKeys.Clear();ReloadUi.CheckHotkey();}
            focusQueries=0;
            for(int frame=0;frame<10000;frame++)ReloadUi.CheckHotkey();
            Check(focusQueries==0,"idle frame walked focus tree");
            Console.WriteLine("PASS hotkey 10000 idle frames: focus queries=0");
            slTyping=true;Down();Check(focusQueries==1,"missing focus gate");slTyping=false;ReloadUi.CheckHotkey();Check(confirms==0,"typing or held key activated restart");Up();
            slNativeConflict=true;Down();Up();slNativeConflict=false;Check(confirms==0,"native input conflict activated restart");
            answer=Task.FromResult(false);Down();WaitDialog(()=>!LanCrew.Plugin.Deciding);Check(confirms==1&&writes==0&&exits==0,"decline performed destructive work");Up();
            answer=null;Down();WaitDialog(()=>!LanCrew.Plugin.Deciding);Check(confirms==2&&writes==1&&exits==1,"key bypassed confirmation/verified backup: "+notice);
            ReloadUi.CheckHotkey();Check(confirms==2,"held shortcut repeated");Up();
            Check(Vault(c).List().Count==1&&c.ReadPayload(ActiveEntry).SequenceEqual(Payload(1)),"missing backup/original altered");
            foreach(var failure in new[]{Fault.CorruptNew,Fault.BlockWrite}){
                // Each failure uses another temporary archive so a previously valid backup cannot mask it.
                Test("hotkey-adjacent verified backup rejection "+failure,other=>TryRestart(other,Save(other),failure,random?"Random":"Same"));
            }
        });
    }
}
