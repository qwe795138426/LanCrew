using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static readonly List<GameAction> observedQueue = new();
    static void RecordEnqueue(GameAction action)=>observedQueue.Add(action);
    // Replace only the native queue body. Keep the installed LAN prefix in the call path.
    static IEnumerable<CodeInstruction> QueueBoundary(IEnumerable<CodeInstruction> instructions){
        yield return CodeInstruction.LoadArgument(1);
        yield return CodeInstruction.Call(typeof(Tests),nameof(RecordEnqueue));
        yield return new(System.Reflection.Emit.OpCodes.Ret);
    }
    static void SlOpeningProductionTests()
    {
        Test("LAN idle and post-SL keep both card inputs around a turn end in exact order",c=>{
            slFault="ok";var point=SlSetup(c);
            var method=AccessTools.Method(typeof(ActionQueueSynchronizer),nameof(ActionQueueSynchronizer.RequestEnqueue));
            Check(Harmony.GetPatchInfo(method)!.Prefixes.Any(p=>p.PatchMethod.DeclaringType==typeof(ReloadBlockPlay)),"missing production queue guard");
            var queue=Blank<ActionQueueSynchronizer>();
            void Probe(){
                GameAction[] input=[Blank<PlayCardAction>(),Blank<EndPlayerTurnAction>(),Blank<PlayCardAction>()];
                var before=input.Select(a=>a.State).ToArray();observedQueue.Clear();
                foreach(var a in input)queue.RequestEnqueue(a);
                Check(observedQueue.Count==input.Length && input.Zip(observedQueue).All(p=>ReferenceEquals(p.First,p.Second)) &&
                    input.Select(a=>a.State).SequenceEqual(before),"ordinary input dropped, duplicated, reordered or mutated by SL guard");
            }
            Hooks.Patch(method,transpiler:new HarmonyMethod(typeof(Tests),nameof(QueueBoundary)));
            try{
                Probe();SlPump(()=>QuickReload.StartApproved("",point));
                Check(QuickReload.Completed==1 && !QuickReload.InputIsolated,"SL did not release input");Probe();
            }finally{observedQueue.Clear();Hooks.Unpatch(method,AccessTools.Method(typeof(Tests),nameof(QueueBoundary)));}
        });
        Test("SL staggered endpoints invalidate only unverified round through encoded wait/state/inspect",c=>{
            slFault="staggered";var point=SlSetup(c);SlPump(()=>QuickReload.StartApproved("",point));
            Check(QuickReload.Completed==1 && slPublished==1 && slRestored==0,"normal progress treated as divergence: "+QuickReload.LastFailure);
            Check(slPackets.Any(x=>x.Frame.Operation=="inspect" && x.Frame.Detail=="2") &&
                slPackets.Count(x=>x.Frame.Operation=="commit")==2 && slLoads==1,"did not resample or retried committed load");
            Console.WriteLine("OPENING staggered: rounds=2 committedLoad=1 published=1 no-verified-summary-rewrite=true");
        });
        Test("SL opening native choice access blocks unrelated player actions but permits hook/resume work",c=>{
            slFault="drop-ready";var point=SlSetup(c);SlPump(()=>QuickReload.StartApproved("",point));
            // Install an actual client commit through the encoded protocol, then hold its native opening.
            slFault="opening-stuck";slAuto=false;
            var client=Blank<NetClientGameService>();AccessTools.PropertySetter(client.GetType(),"NetClient").Invoke(client,[Blank<ENetClient>()]);
            AccessTools.PropertySetter(typeof(LanSession),"ClientService").Invoke(null,[client]);AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[null]);
            AccessTools.PropertySetter(typeof(LanSession),"LocalId").Invoke(null,[2UL]);SetField("watched",null);
            AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(RunManager.Instance,[client]);
            var f=new ReloadFrame{Operation="probe",Safety=1,Index=2,Request=Guid.NewGuid().ToString("N"),Session=AdmissionTransport.Session,
                Epoch=1,RunId=point.Entry.Id,Revision=point.Entry.Revision,Digest=point.Entry.PayloadHash,Length=point.Bytes.Length,Slots=[1,2,3]};
            void From(string op)=>SlPacket(client,1,f with{Operation=op});
            From("probe");From("begin");SlPacket(client,1,f with{Operation="chunk",Data=point.Bytes,Index=0});
            SlDrain(()=>From("prepare"),()=>slPackets.Any(x=>x.Target==1&&x.Frame.Operation=="ready"));From("check");
            SlPump(async ()=>{
                From("commit");From("setup");From("load");
                var choice=new BlockingPlayerChoiceContext();var remote=new BlockingPlayerChoiceContext();
                remote.SignalPlayerChoiceBegun(RunManager.Instance.DebugOnlyGetState()!.Players[2],0).GetAwaiter().GetResult();Check(ReloadChoices.Pending&&!ReloadChoices.Local,"remote choice uncovered local UI");
                choice.SignalPlayerChoiceBegun(RunManager.Instance.DebugOnlyGetState()!.Players[1],0).GetAwaiter().GetResult();Check(ReloadChoices.Local && ReloadChoices.Pending,"native local choice not enabled");
                Check(!ReloadBlockPlay.Allows(Blank<PlayCardAction>()) && ReloadBlockPlay.Allows(new GenericHookGameAction(0,2,GameActionType.Combat)),"unrelated play allowed or hook blocked");
                Blank<ActionQueueSynchronizer>().RequestEnqueue(Blank<PlayCardAction>());
                foreach(var name in new[]{"OnGiveUpButtonPressed","OnDisconnectButtonPressed","OnSaveAndQuitButtonPressed"})
                    AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu.NPauseMenu),name).Invoke(Blank<MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu.NPauseMenu>(),[null]);
                AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen),"OnMapPointSelectedLocally").Invoke(Blank<MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen>(),[null]);
                var deadline=(ulong)SlField("Deadline")!;
                for(int i=0;i<240;i++)SlCall("Diagnostic",SlAttempt,i%2==0?"opening-choice":"preverify-change");
                Check((int)SlField("DiagnosticCount")!<=24 && SlField("Observed")!.ToString()!.Contains("PreverifyChange") && (ulong)SlField("Deadline")! == deadline,"diagnostics unbounded or extended deadline");
                choice.SignalPlayerChoiceEnded().GetAwaiter().GetResult();Check(!ReloadChoices.Local && ReloadChoices.Pending,"choice scope leaked");remote.SignalPlayerChoiceEnded().GetAwaiter().GetResult();
                slFault="ok";slOpeningKind=OpeningKind.Play;
                await (Task)AccessTools.Method(typeof(QuickReload),"Frame").Invoke(null,[])!;
                // Cancellation/session loss must stop this pending load without a success receipt.
                From("failed");
            });
            Check(QuickReload.Completed==0 && slReturned==1 && !slPackets.Any(x=>x.Target==1&&x.Frame.Operation=="verified"),"canceled opening verified");
        });
        SlRoundReviewTests();
        SlNativeOpeningTests();
        SlRecoveryEntryTests();
    }
    static byte[] SlAdvance(byte[] bytes,string mode){
        var run=SaveLibrary.Decode(bytes,false);
        if(mode=="rng-progress"){
            var key=Enum.GetValues<MegaCrit.Sts2.Core.Entities.Rngs.RunRngType>()[0];
            run.SerializableRng.Rngs[key]=new(){counter=1,state0=1,state1=2,state2=3,state3=4};
        }else{
            Check(run.Players[0].Deck.Count==1,"card-swap fixture count");
            run.Players[0].Deck[0]=new(){Id=new("CARD","FIXTURE_B")};
        }
        var result=SlBytes(run);Check(SlDigest(result)!=SlDigest(bytes),"full projection ignored synthetic progression");return result;
    }
    static async Task SlUntil(Func<bool> done){
        var until=Environment.TickCount64+3000;
        while(!done()){Check(Environment.TickCount64<until,"controlled async boundary stalled");await Task.Delay(1);}
    }
    static (NetClientGameService Client,ReloadFrame Frame) SlNewClient(VerifiedSave point){
        slAuto=false;
        var client=Blank<NetClientGameService>();AccessTools.PropertySetter(client.GetType(),"NetClient").Invoke(client,[Blank<ENetClient>()]);
        AccessTools.PropertySetter(typeof(LanSession),"ClientService").Invoke(null,[client]);AccessTools.PropertySetter(typeof(LanSession),"LocalId").Invoke(null,[2UL]);
        AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[null]);SetField("watched",null);
        AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(RunManager.Instance,[client]);
        var f=new ReloadFrame{Operation="probe",Safety=1,Index=1,Request=Guid.NewGuid().ToString("N"),Session=AdmissionTransport.Session,
            Epoch=1,RunId=point.Entry.Id,Revision=point.Entry.Revision,Digest=point.Entry.PayloadHash,Length=point.Bytes.Length,Slots=[1,2,3]};
        return(client,f);
    }
    static async Task<(NetClientGameService Client,ReloadFrame Frame)> SlLoadedClient(VerifiedSave point){
        var (client,f)=SlNewClient(point);
        void From(string op)=>SlPacket(client,1,f with{Operation=op});
        From("probe");From("begin");SlPacket(client,1,f with{Operation="chunk",Data=point.Bytes,Index=0});From("prepare");
        await SlUntil(()=>slPackets.Any(x=>x.Frame.Operation=="ready"));From("check");From("commit");From("setup");From("load");
        await SlUntil(()=>slPackets.Any(x=>x.Frame.Operation=="loaded"));return(client,f);
    }
    static int slHoldRound;
    static QuickReload.OpeningSample? slHeldCandidate;
    static TaskCompletionSource? slSampleArrived,slSampleResume;
    static void SlHoldSample(int round,ref Task<QuickReload.OpeningSample?> __result){
        if(slHoldRound!=round || round==0)return;
        slHoldRound=0;__result=Hold(__result);
        static async Task<QuickReload.OpeningSample?> Hold(Task<QuickReload.OpeningSample?> sample){
            var result=await sample;slHeldCandidate=result;slSampleArrived!.SetResult();await slSampleResume!.Task;return result;
        }
    }
    // Snapshot the real coordinator on entry to Everyone(reviewed), before a full
    // quorum can synchronously pass it. Never infer receipts from review broadcasts.
    sealed record SlReviewBarrier(ulong At,ulong Deadline,ulong OpeningDeadline,string Awaiting,int Round,int Reported,int Started,
        int Reviewed,int Frozen,bool Dirty,string HostState,HashSet<ulong> Expected,HashSet<ulong> States,HashSet<ulong> Replies){
        public bool OriginalDeadline=>OpeningDeadline==slLoadDeadline && Deadline==slLoadDeadline && slLoadDeadline==slLoadAt+30000;
        public bool SameRound=>Awaiting=="reviewed" && Round>0 && Reported==Round && Started==Round && Frozen==0 &&
            Expected.SetEquals([1,2,3]) && States.SetEquals(Expected) && HostState.Length==64;
        public bool FullQuorum=>SameRound && Reviewed==Round && Replies.SetEquals(Expected);
        public bool OnlyThirdMissing=>SameRound && Reviewed==Round && !Dirty && Replies.SetEquals([1,2]);
    }
    static readonly List<SlReviewBarrier> slHostReviews=[];
    static readonly List<(ulong Sender,ReloadFrame Frame)> slWaitReviews=[];
    static ulong slLoadAt,slLoadDeadline,slReviewJumpFrom;
    static bool slWaitedThroughDeadline,slUseWaitReview;
    static SlReviewBarrier? slReviewAtFailure;
    static SlReviewBarrier SlReadReview(){
        var replies=(Dictionary<string,HashSet<ulong>>)SlField("Replies")!;
        return new(slNow,(ulong)SlField("Deadline")!,(ulong)SlField("OpeningDeadline")!,(string)SlField("Awaiting")!,
            (int)SlField("Inspection")!,(int)SlField("ReportedInspection")!,(int)SlField("ReviewStarted")!,
            (int)SlField("ReviewedInspection")!,(int)SlField("FrozenInspection")!,(bool)SlField("StateDirty")!,(string)SlField("ActualState")!,
            new((HashSet<ulong>)SlField("Expected")!),new(((Dictionary<ulong,string>)SlField("States")!).Keys),new(replies.GetValueOrDefault("reviewed")??[]));
    }
    static void SlAuditReview(string phase){if(phase=="reviewed")slHostReviews.Add(SlReadReview());}
    static async Task SlRecoveringChoice(string mode,Action fail){
        var world=RunManager.Instance.DebugOnlyGetState()!;var player=world.Players[1];
        var choice=new BlockingPlayerChoiceContext();var attempt=SlAttempt!;
        await choice.SignalPlayerChoiceBegun(player,0);Check(!slMaskVisible && ReloadChoices.Local,"native choice remained covered");
        bool canceledUnderMask=false;int protectedChecks=0;
        using var registration=((CancellationTokenSource)SlField("Stop")!).Token.Register(()=>{
            canceledUnderMask=slMaskVisible && QuickReload.InputIsolated && !QuickReload.OpeningOwned && !ReloadChoices.Local;
        });
        bool AllowsUnrelated()=>(bool)AccessTools.Method(typeof(ReloadBlockUnrelated),"Prefix").Invoke(null,null)!;
        async Task AssertProtected(){
            Check(ReferenceEquals(world,RunManager.Instance.DebugOnlyGetState()) && ReferenceEquals(attempt,SlAttempt) &&
                QuickReload.Busy && slMaskVisible && !QuickReload.CanRetry,"live world released or retry enabled during recovery");
            await choice.SignalPlayerChoiceEnded();await choice.SignalPlayerChoiceBegun(player,0);
            ReloadUi.ChoiceAccess(true); // even a stale caller cannot uncover recovery
            Check(slMaskVisible && !ReloadChoices.Local && !ReloadChoices.Pending && !QuickReload.OpeningOwned && QuickReload.InputIsolated,"late choice callback reopened recovery");
            Check(!AllowsUnrelated() && !ReloadBlockPlay.Allows(Blank<PlayCardAction>()) && ReloadBlockPlay.Allows(new GenericHookGameAction(0,2,GameActionType.Combat)),"recovery player/automatic isolation wrong");
            Blank<ActionQueueSynchronizer>().RequestEnqueue(Blank<PlayCardAction>());
            foreach(var name in new[]{"OnGiveUpButtonPressed","OnDisconnectButtonPressed","OnSaveAndQuitButtonPressed"})
                AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu.NPauseMenu),name).Invoke(Blank<MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu.NPauseMenu>(),[null]);
            AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen),"OnMapPointSelectedLocally").Invoke(Blank<MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen>(),[null]);
            protectedChecks++;
        }
        slReturnGate=new();fail();await SlUntil(()=>slReturned==1);
        Check(canceledUnderMask && slExitPrompts==0,"choice access survived cancellation or premature exit fallback");
        await AssertProtected();
        bool fault=mode!="recovering-choice", manual=mode=="recovering-choice-manual";
        if(fault){
            slReturnGate.SetException(new IOException("fixture return failed before cleanup"));
            await SlUntil(()=>slExitAction!=null || !QuickReload.Busy);
            Check(slExitPrompts==1 && slExitAction!=null && SlField("ExitRequest") is TaskCompletionSource<bool>,"fault dismissed old scene without safe exit action");
            QuickReload.Tick();await AssertProtected();
            Check(slReturned==1 && slLoads==1,"exit fault automatically retried exit or SL");
            if(manual){
                slReturnGate=new();var exit=slExitAction!;exit();exit(); // the explicit exit-only action is one-shot
                await SlUntil(()=>slReturned==2);await AssertProtected();
            }
        }
        AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(RunManager.Instance,[null]);
        if(fault && !manual)QuickReload.Tick(); // late native cleanup, no second exit request
        else slReturnGate.SetResult();
        await SlUntil(()=>!QuickReload.Busy);slExitAction?.Invoke();
        Check(!slMaskVisible && !QuickReload.InputIsolated && AllowsUnrelated() && ReloadBlockPlay.Allows(Blank<PlayCardAction>()),"input never released after safe exit");
        Check(slReturned==(manual?2:1) && slLoads==1 && slPublished==0 && !QuickReload.CanRetry && QuickReload.Completed==0 && !RunStateTrust.Trusted,"exit fallback retried SL or replayed a stale exit");
        Console.WriteLine($"RECOVERING-INPUT {mode}: cancellationUnderMask={canceledUnderMask} protectedHandlerChecks={protectedChecks} exitPrompts={slExitPrompts} exitCalls={slReturned} localLoads={slLoads} isolatedAfterCleanup={QuickReload.InputIsolated}");
    }
    static int slSlotReleases,slEndingNotifications;
    static void SlCountEnding()=>slEndingNotifications++;
    static void SlCountRelease()=>slSlotReleases++;
    static void SlExitWatchdogTests(){
        foreach(var mode in new[]{"pending","returned-dirty","manual-pending","late-fault","late-success","manual-dirty","sync-fault","cancel-fault"})
        Test("SL native exit and cleanup are independent: "+mode,c=>{
            slFault="ok";var point=SlSetup(c);
            SlPump(async ()=>{
                var (client,frame)=await SlLoadedClient(point);
                var gate=slReturnGate=new();slProgress="";
                using var cancelFault=mode=="cancel-fault" ? ((CancellationTokenSource)SlField("Stop")!).Token.Register(
                    ()=>throw new IOException("synthetic cancellation callback")) : default;
                slSyncExitFault=mode=="sync-fault";
                try { SlPacket(client,1,frame with{Operation="failed"}); } finally { slSyncExitFault=false; }
                Check(slReturned==1 && QuickReload.InputIsolated,"exit was not started under mask");
                if(mode=="returned-dirty")gate.SetResult();
                if(mode is "manual-pending" or "manual-dirty")gate.SetException(new IOException("native exit fault"));
                await Task.Yield();
                Console.WriteLine($"EXIT {mode} before cleanup: busy={QuickReload.Busy} mask={slMaskVisible} prompts={slExitPrompts}");
                Check(QuickReload.Busy && slMaskVisible && QuickReload.InputIsolated && !QuickReload.CanRetry,"native completion released live world");
                if(mode is "manual-pending" or "manual-dirty"){
                    await SlUntil(()=>slExitAction!=null);
                    gate=slReturnGate=new();var old=slExitAction!;old();old();await SlUntil(()=>slReturned==2);
                    if(mode=="manual-dirty"){
                        gate.SetResult();await SlUntil(()=>slExitPrompts==2);old();
                    }
                }
                var calls=slReturned;
                bool settled=mode is "returned-dirty" or "sync-fault" or "manual-dirty";
                if(!settled){
                    slNow+=29999;QuickReload.Tick();
                    Check(!slProgress.Contains("超时"),"premature exit timeout");
                }
                for(int i=0;i<3;i++){
                    slNow+=60000;QuickReload.Tick();QuickReload.OnBackgrounded();await Task.Yield();
                    if(!settled)slExitAction?.Invoke();
                    Check(slReturned==calls && slMaskVisible && QuickReload.InputIsolated && !QuickReload.CanRetry,"postcommit watchdog repeated exit/reload or dismissed mask");
                }
                if(settled)Check(slExitPrompts==calls && slExitAction!=null,"no exit action after incomplete return");
                else Check(slProgress.Contains("超时") && slProgress.Contains("关闭游戏") && slExitAction!=null && slExitPrompts>calls-1,"no actionable fallback while native task blocked");
                if(mode is "late-fault" or "late-success"){
                    if(mode=="late-fault")gate.SetException(new IOException("late fault"));else gate.SetResult();
                    await SlUntil(()=>slExitPrompts==2);
                    Check(QuickReload.InputIsolated && slExitPrompts==2,"late fault did not remain isolated");
                }
                AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(RunManager.Instance,[null]);
                var cleaning=AccessTools.PropertySetter(typeof(RunManager),"IsCleaningUp");
                cleaning.Invoke(RunManager.Instance,[true]);
                try {
                    QuickReload.Tick();slExitAction?.Invoke();await Task.Yield();
                    Check(slMaskVisible && QuickReload.InputIsolated && slReturned==calls,"cleanup in progress lost isolation or repeated native exit");
                }finally{cleaning.Invoke(RunManager.Instance,[false]);}
                QuickReload.Tick();await SlUntil(()=>!QuickReload.Busy);
                Check(!slMaskVisible && !QuickReload.InputIsolated && !QuickReload.CanRetry && !RunStateTrust.Trusted && slLoads==1,"cleanup did not retire failed world");
                slExitAction?.Invoke();gate.TrySetException(new IOException("retired return"));await Task.Yield();
                Check(slReturned==calls && !QuickReload.Busy && QuickReload.Completed==0,"retired exit revived");
                Console.WriteLine($"EXIT {mode} after cleanup: busy={QuickReload.Busy} mask={slMaskVisible} calls={calls} prompts={slExitPrompts}");
            });
        });
    }
    static void SlLateExitTest(){
        Test("SL pending native exit loses authority on reset before replacement load",c=>{
            slFault="ok";var point=SlSetup(c);
            var release=AccessTools.Method(typeof(RunStorage),"ReleaseLanSlot");
            var ending=AccessTools.Method(typeof(RunEndFlow),nameof(RunEndFlow.ReloadFailed));
            Hooks.Patch(release,prefix:new HarmonyMethod(typeof(Tests),nameof(SlCountRelease)));
            Hooks.Patch(ending,prefix:new HarmonyMethod(typeof(Tests),nameof(SlCountEnding)));
            try{
                SlPump(async ()=>{
                    var (client,frame)=await SlLoadedClient(point);
                    var oldChoice=new BlockingPlayerChoiceContext();ReloadChoices.Begin(oldChoice,2);
                    var gate=slReturnGate=new();
                    var failure=(Task)AccessTools.Method(typeof(QuickReload),"Fail").Invoke(null,[SlAttempt,"fixture failure",false,false])!;
                    for(int i=0;i<3;i++){
                        slNow+=60000;QuickReload.Tick();QuickReload.OnBackgrounded();SlPacket(client,1,frame with{Operation="commit"});
                        Check(!failure.IsCompleted && slMaskVisible && QuickReload.InputIsolated && !ReloadChoices.Pending && slReturned==1 &&
                            slLoads==1 && slExitPrompts==1 && slExitAction!=null && !QuickReload.CanRetry,"pending exit missing safe action or repeated commit/exit");
                    }
                    var next=SlSetup(c);AdmissionTransport.AcceptHost(frame.Session); // new binding to the same host room
                    var (replacement,f)=await SlLoadedClient(next);
                    var current=SlAttempt;var slot=RunStorage.Slot!;var choice=new BlockingPlayerChoiceContext();ReloadChoices.Begin(choice,2);
                    slSlotReleases=slEndingNotifications=0;
                    await SlUntil(()=>failure.IsCompleted);await failure;
                    Check(!gate.Task.IsCompleted,"reset waited for the old native operation");
                    gate.SetResult();await Task.Yield();
                    ReloadChoices.End(oldChoice);SlPacket(client,1,frame with{Operation="failed"});
                    var staleReleases=slSlotReleases;var staleEndings=slEndingNotifications;
                    Check(ReferenceEquals(current,SlAttempt) && ReferenceEquals(slot,RunStorage.Slot) && slot.Exists && !slot.HasConflict() &&
                        ReloadChoices.Local && !slMaskVisible && QuickReload.InputIsolated && QuickReload.OpeningOwned && RunStateTrust.Trusted &&
                        QuickReload.LastFailure==null && slReturned==0,"retired exit or choice disturbed replacement load");
                    ReloadChoices.End(choice);
                    void From(string op,string digest="")=>SlPacket(replacement,1,f with{Operation=op,Detail="1",State=digest});
                    From("inspect");await SlUntil(()=>slPackets.Any(x=>x.Frame.Operation=="state"));
                    From("review");await SlUntil(()=>slPackets.Any(x=>x.Frame.Operation=="reviewed"));
                    var state=(string)SlField("ActualState")!;
                    foreach(var op in new[]{"verify","release","complete","complete"})From(op,state);
                    Check(QuickReload.Completed==1 && slLoads==1 && !QuickReload.Busy && slPublished==0,"replacement did not complete exactly once");
                    Console.WriteLine($"LATE-EXIT staleSlotReleaseCalls={staleReleases} replacementCompleted={QuickReload.Completed} staleEndingNotifications={staleEndings}");
                    Check(staleReleases==0,"retired native exit requested release of the replacement room's working slot");
                    Check(staleEndings==0,"retired failure notified the replacement room's ending handler");
                });
            }finally{
                Hooks.Unpatch(release,AccessTools.Method(typeof(Tests),nameof(SlCountRelease)));
                Hooks.Unpatch(ending,AccessTools.Method(typeof(Tests),nameof(SlCountEnding)));
            }
        });
    }
    static void SlRoundReviewTests(){
        foreach(var mode in new[]{"rng-progress","cards-progress","rng-progress-wait","cards-progress-wait","drop-review"})
        Test("SL all-member full candidate review through encoded packets: "+mode,c=>{
            slFault=mode.Replace("-wait","");var point=SlSetup(c);slUseWaitReview=mode.EndsWith("-wait");
            SlPump(()=>QuickReload.StartApproved("",point));
            ulong[] Targets(string op)=>slPackets.Where(x=>x.Frame.Operation==op).Select(x=>x.Target).Order().ToArray();
            var commits=Targets("commit");var loads=Targets("load");var verifies=Targets("verify");
            Check(commits.SequenceEqual([2UL,3UL]) && loads.SequenceEqual([2UL,3UL]) && slLoads==1,"repeated/omitted committed load");
            Check(slHostReviews.Count>0 && slHostReviews.All(r=>r.SameRound && r.OriginalDeadline && r.At<slLoadDeadline),"host review missing or load deadline changed");
            var first=slHostReviews[0];var last=slHostReviews[^1];
            if(mode=="drop-review"){
                Check(slHostReviews.Count==1 && first.Round==1 && first.OnlyThirdMissing && slReviewJumpFrom==first.At && slWaitedThroughDeadline,
                    "accelerated before host and second seat completed full review or failed before original deadline");
                Check(slReviewAtFailure is {Round:1,OnlyThirdMissing:true,OriginalDeadline:true} && slReviewAtFailure.At==slLoadDeadline+1 &&
                    verifies.Length==0 && Targets("release").Length==0 && Targets("complete").Length==0,"missing peer bypassed review or changed opening deadline");
                Check(slFailureKind=="timeout" && QuickReload.Completed==0 && slPublished==0 && slReturned==1 && slRestored==1,"missing full review did not timeout/protect");SlCheckRecovery(point);
                Console.WriteLine($"REVIEW-TIMEOUT hostReviewed={first.Reviewed} missingOnlyThird={first.OnlyThirdMissing} acceleratedAt={slReviewJumpFrom} originalDeadline={slLoadDeadline} deadlineAtFailure={slReviewAtFailure!.OpeningDeadline} stoppedAt={slReviewAtFailure.At} category={slFailureKind} restored={slRestored} returned={slReturned}");
            }else{
                Check(QuickReload.Completed==1 && slPublished==1 && slRestored==0,"full-only progress failed instead of converging");
                Check(slHostReviews.Count==2 && first.Round==1 && first.Dirty && first.Replies.SetEquals(first.Expected) && first.Reviewed==0 &&
                    last.Round==2 && !last.Dirty && last.FullQuorum && first.HostState!=last.HostState,"changed first candidate not revoked or second full quorum missing");
                Check(slPackets.Where(x=>x.Frame.Operation=="inspect").Select(x=>x.Frame.Detail).Distinct().SequenceEqual(new[]{"1","2"}) &&
                    Targets("review").Length==4 && verifies.SequenceEqual([2UL,3UL]) &&
                    slPackets.Where(x=>x.Frame.Operation=="verify").All(x=>x.Frame.Detail=="2" && x.Frame.State==last.HostState),"full-review quorum bypass or wrong freeze");
                Check(slUseWaitReview?slWaitReviews is [{Sender:2,Frame:{Operation:"reviewed",Detail:"wait:1",State:""}}]:slWaitReviews.Count==0,
                    "encoded guest invalidation did not use reviewed + wait:round + empty state");
            }
            SlAssertCaptureSpacing();
            Console.WriteLine($"FULL-REVIEW {mode}: rounds={slHostReviews.Count} hostReviewed={last.Reviewed} receipts={last.Replies.Count}/{last.Expected.Count} originalDeadline={last.OriginalDeadline} waitEmpty={slWaitReviews.Count(x=>x.Frame.State.Length==0)} commitSends={commits.Length} loadSends={loads.Length} localLoads={slLoads} verifySends={verifies.Length} publication={slPublished}");
        });
        try{
            foreach(var mode in new[]{"early-verify","stale-return","verify-replay","rng-progress","cards-progress","recovering-choice","recovering-choice-fault","recovering-choice-manual"})
            Test("SL controlled production client interleaving: "+mode,c=>{
                slFault=mode is "rng-progress" or "cards-progress"?mode:"ok";var point=SlSetup(c);
                slHoldRound=0;slSampleArrived=new();slSampleResume=new();
                SlPump(async ()=>{
                    var (client,f)=await SlLoadedClient(point);
                    void From(string op,int round=1,string state="")=>SlPacket(client,1,f with{Operation=op,Detail=round.ToString(),State=state});
                    bool Reported(string op,int round)=>slPackets.Any(x=>x.Frame.Operation==op && x.Frame.Detail==round.ToString());
                    if(mode.StartsWith("recovering-choice")){await SlRecoveringChoice(mode,()=>From("failed"));return;}
                    int current=1;
                    if(mode=="stale-return")slHoldRound=1;
                    From("inspect");
                    if(mode=="stale-return"){
                        await slSampleArrived.Task;Check(!Reported("state",1),"held first sample reported");
                        slLive.Players[0].CurrentHp++;current=2;From("inspect",2);
                    }
                    await SlUntil(()=>Reported("state",current));
                    string candidate=(string)SlField("ActualState")!;
                    if(mode=="early-verify"){
                        From("review");await SlUntil(()=>Reported("reviewed",1));
                        slHoldRound=2;current=2;From("inspect",2);await slSampleArrived.Task;
                        Check((int)SlField("ReportedInspection")! == 0 && (string)SlField("ActualState")! == "","new start did not revoke prior candidate");
                        From("verify",2,candidate);
                        Check(!Reported("verified",2) && !(bool)SlField("VerificationStarted")! && QuickReload.Busy,"early verify borrowed identical prior digest");
                        slSampleResume.SetResult();await SlUntil(()=>Reported("state",2));
                        Check((string)SlField("ActualState")! == candidate,"early-verify fixture digest not identical");
                    }
                    if(mode is "rng-progress" or "cards-progress"){
                        var evidence=ReloadOpening.Read();slLive=SaveLibrary.Decode(SlAdvance(SlBytes(slLive),mode),false);
                        Check(ReloadOpening.Read()==evidence,"full-only mutation changed light witness");
                        SlCall("ObserveCandidate",SlAttempt);Check(!(bool)SlField("StateDirty")!,"light witness detected full-only fixture");
                        From("review");await SlUntil(()=>slPackets.Any(x=>x.Frame.Operation=="reviewed"&&x.Frame.Detail=="wait:1"));
                        var invalidation=slPackets.Single(x=>x.Frame.Operation=="reviewed");
                        Check(invalidation.Target==1 && invalidation.Frame is {Detail:"wait:1",State:""} && (int)SlField("ReviewedInspection")! == 0 && (bool)SlField("StateDirty")!,"full review did not send empty wait or revoke old candidate");
                        current=2;From("inspect",2);await SlUntil(()=>Reported("state",2));candidate=(string)SlField("ActualState")!;
                    }
                    From("review",current);await SlUntil(()=>Reported("reviewed",current));From("verify",current,candidate);
                    Check(Reported("verified",current) && (int)SlField("FrozenInspection")! == current,"valid reviewed round did not freeze");
                    var frozen=SlField("Frozen");var witness=SlField("Evidence");var actual=SlField("ActualState");var receipts=slPackets.Count(x=>x.Frame.Operation=="state");
                    if(mode=="stale-return"){
                        Check(slHeldCandidate!.Value.State!=(string)actual! && slHeldCandidate.Value.Evidence!=(OpeningEvidence)witness!,"stale-sample fixture did not differ from frozen state/witness");
                        slSampleResume.SetResult();await SlUntil(()=>slTasks.All(t=>t.IsCompleted));
                        Check(Equals(frozen,SlField("Frozen")) && Equals(witness,SlField("Evidence")) && Equals(actual,SlField("ActualState")) &&
                            receipts==slPackets.Count(x=>x.Frame.Operation=="state"),"old async sample mutated frozen result or sent state");
                    }
                    if(mode=="verify-replay"){
                        var deadline=(ulong)SlField("Deadline")!;
                        foreach(var delta in new[]{500UL,100UL,1UL}){
                            slNow=deadline-delta;From("verify",current,candidate);
                            Check((ulong)SlField("Deadline")! == deadline && slPackets.Count(x=>x.Frame.Operation=="verified")==1,"repeat verify extended first freeze deadline or reused candidate");
                        }
                        slNow=deadline+1;From("verify",current,candidate);
                        await SlUntil(()=>!QuickReload.Busy);
                        Check(slFailureKind=="timeout" && slReturned==1 && QuickReload.Completed==0 && !RunStateTrust.Trusted && !Reported("finished",current),"missing release did not timeout at original deadline");
                    }else{
                        From("release",current,candidate);From("complete",current,candidate);
                        Check(QuickReload.Completed==1 && slLoads==1 && slReturned==0,"controlled interleaving failed stable completion");
                    }
                    SlAssertCaptureSpacing();
                    Console.WriteLine("ROUND-FENCE "+mode+": encoded=true syntheticClock=true reportsOwned=true immutableFreeze=true verifiedOnce=true");
                });
            });
        }finally{slHoldRound=0;slSampleArrived=slSampleResume=null;}
    }

}
