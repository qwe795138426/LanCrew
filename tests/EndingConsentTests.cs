using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Label = Godot.Label;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static readonly List<ReloadFrame> endingFrames=[];
    static readonly List<(ulong Peer,ReloadFrame Frame)> endingReplies=[];
    static readonly List<string> endingPrompts=[];
    static bool endingGuestDiverged;
    static TaskCompletionSource<bool>? endingConsent;
    static string endingStatus="";
    static void ResetEndingConsent(){
        endingFrames.Clear();endingReplies.Clear();endingPrompts.Clear();endingGuestDiverged=false;endingConsent=null;endingStatus="";
    }
    // Observe the real button's retry call: the guest diverges after that ordinary
    // choice, but before StartApproved creates/sends probe. Host remains trusted.
    static void EndingRetrySelected(bool allowDiverged){
        if(!endingFault.StartsWith("peer-desync") || endingGuestDiverged)return;
        Check(RunStateTrust.Trusted && endingPrompts.Count==0 && !allowDiverged && endingFrames.All(f=>f.Operation!="probe"),
            "ordinary ending selection already authorized unknown divergence");
        endingGuestDiverged=true;
    }
    static bool EndingConsentPrompt(string title,string text,string? confirm,string pageName,ref Task<bool> __result){
        Check(title.Contains("失步") && text.Contains("已失步") && text.Contains("可信保存点") &&
            confirm=="使用可信保存点" && pageName=="EndingRetryDesync","ending consent missing explicit desync warning");
        endingPrompts.Add(text);__result=(endingConsent=new()).Task;return false;
    }
    static bool EndingPage(object d){
        AccessTools.Field(d.GetType(),"Status").SetValue(d,Blank<Label>());return false;
    }
    static void EndingStatus(Label? _,string text)=>endingStatus=text;
    static IEnumerable<CodeInstruction> EndingChoiceEffects(IEnumerable<CodeInstruction> code){
        foreach(var op in EndingFailEffects(code)){
            if(op.operand is MethodInfo m && m==AccessTools.PropertySetter(typeof(Label),"Text")){
                op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(EndingStatus));
            }
            yield return op;
        }
    }
    static void InstallEndingConsentBoundaries(){
        HarmonyMethod Hook(string name)=>new(typeof(Tests),name);
        Hooks.Patch(AccessTools.Method(typeof(QuickReload),"RetryEnding"),prefix:Hook(nameof(EndingRetrySelected)));
        Hooks.Patch(AccessTools.Method(typeof(NativeUi),"Confirm"),prefix:Hook(nameof(EndingConsentPrompt)));
        Hooks.Patch(AccessTools.Method(typeof(NativeUi),"Dismiss"),prefix:Hook(nameof(OutsideEditor)));
        Hooks.Patch(AccessTools.Method(typeof(RunEndFlow),"Show"),prefix:Hook(nameof(EndingPage)));
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RunEndFlow),"ChooseCore")),transpiler:Hook(nameof(EndingChoiceEffects)));
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RunEndFlow),"WaitFor")),transpiler:Hook(nameof(EngineEffects)));
    }
    static void CheckTrustedEndingChoice(object decision){
        var completed=QuickReload.Completed;
        SlPump(()=>(Task)AccessTools.Method(typeof(RunEndFlow),"Choose").Invoke(null,[decision,true,false])!);
        Check(endingPrompts.Count==0 && !endingGuestDiverged && endingFrames.Single(f=>f.Operation=="probe").AllowDiverged==false &&
            endingReplies.Where(x=>x.Frame.Operation is "available" or "checked").All(x=>x.Frame.Detail=="trusted") &&
            endingFrames.Count(f=>f.Operation=="commit")==1 && QuickReload.Completed==completed+1 && increments==1 &&
            !RunEndFlow.Pending && RunStateTrust.Trusted,"trusted ending button changed: "+QuickReload.LastFailure);
        Check(File.ReadAllBytes(WorkingPath).SequenceEqual(Catalog.ReadPayload(SaveLibrary.ActiveEntry!)) && !RunStorage.Slot!.HasConflict(),
            "trusted ending retry bypassed native write/readback lease");
        Console.WriteLine("ENDING-CONSENT trustedChoice: explicitPrompts=0 allowDiverged=false commits=1 nativeIncrements=1 completed=1 realCodec=true realChoose=true");
    }
    static void CheckEndingConsent(object decision,VerifiedSave point,string mode){
        var before=Tree(Path.Combine(Catalog.RootPath,point.Entry.Id));var working=Tree(Path.GetDirectoryName(WorkingPath)!);
        var journal=File.ReadAllBytes(LeaseFile);var completed=QuickReload.Completed;
        var prior=SynchronizationContext.Current;using var pump=new MainThreadPump();SynchronizationContext.SetSynchronizationContext(pump);
        Task Choose()=>(Task)AccessTools.Method(typeof(RunEndFlow),"Choose").Invoke(null,[decision,true,false])!;
        void Until(Func<bool> done){
            var deadline=Environment.TickCount64+8000;
            while(!done()){Check(Environment.TickCount64<deadline,"ending consent stalled: "+mode+" "+QuickReload.LastFailure);pump.Next()?.Invoke();}
        }
        void Done(Task task){Until(()=>task.IsCompleted&&!QuickReload.Busy);task.GetAwaiter().GetResult();}
        try{
            Console.WriteLine($"ENDING-CONSENT begin mode={mode} entry=production-OnEnded/Choose readyPeers=3");
            Done(Choose());
            var first=endingFrames.Single(f=>f.Operation=="probe");
            Check(endingGuestDiverged && !first.AllowDiverged && endingPrompts.Count==0 && endingFrames.All(f=>f.Operation!="commit") &&
                endingReplies.Any(x=>x.Peer==3&&x.Frame.Operation=="available"&&x.Frame.Detail=="desync"),"first ordinary retry committed or hid guest desync");
            Check(!RunStateTrust.Trusted && endingStatus.Contains("队友已失步") && RunEndFlow.Pending && !QuickReload.CanRetry &&
                QuickReload.Completed==completed && increments==0,"host not informed, ending lost or auto-retry offered");
            Check(Tree(Path.Combine(Catalog.RootPath,point.Entry.Id)).SequenceEqual(before) &&
                Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(working) && File.ReadAllBytes(LeaseFile).SequenceEqual(journal),"unapproved retry changed archive/slot/lease");
            Console.WriteLine("ENDING-CONSENT firstChoice=ordinary guestDivergedBeforeProbe=true hostInitiallyTrusted=true wireAvailable=desync allowDiverged=false commits=0 hostStatus=队友已失步");
            var retry=Choose();Until(()=>endingConsent!=null || retry.IsCompleted);
            Check(endingConsent!=null && !retry.IsCompleted && endingPrompts.Count==1 && endingFrames.Count(f=>f.Operation=="probe")==1 &&
                increments==0,"second choice probed/wrote before explicit consent");
            switch(mode){
                case "peer-desync-identity":
                    AdmissionTransport.Register(new SlotReservations().Reserve(9999,3,"crew",[1],new(){ReloadVersion=3,Platform="Linux"}));break;
                case "peer-desync-lease":File.WriteAllBytes(WorkingPath+".backup",unknown);break;
                case "peer-desync-generation":RunStateTrust.Mark();break;
                case "peer-desync-session":AdmissionTransport.Reset();break;
                case "peer-desync-checkpoint":AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[point.Entry with{Revision=Guid.NewGuid().ToString("N")}]);break;
            }
            endingConsent!.SetResult(mode!="peer-desync-cancel");Done(retry);
            if(mode=="peer-desync"){
                var fresh=endingFrames.Last(f=>f.Operation=="probe");
                Check(fresh.AllowDiverged && fresh.Request!=first.Request && fresh.Index>first.Index && fresh.Epoch==first.Epoch &&
                    endingFrames.Where(f=>f.Operation=="commit").All(f=>f.Request==fresh.Request) && endingFrames.Count(f=>f.Operation=="commit")==1 &&
                    endingReplies.Where(x=>x.Peer==3&&x.Frame.Request==fresh.Request&&x.Frame.Operation is "available" or "checked").Count(x=>x.Frame.Detail=="desync")==2 &&
                    QuickReload.Completed==completed+1 && increments==1 && !RunEndFlow.Pending && RunStateTrust.Trusted,
                    "explicit confirmed ending retry did not use a fresh verified request: "+QuickReload.LastFailure);
                var saved=Catalog.ReadPayload(SaveLibrary.ActiveEntry!);
                Check(File.ReadAllBytes(WorkingPath).SequenceEqual(saved) && !RunStorage.Slot!.HasConflict(),"confirmed ending retry bypassed native write/readback lease");
            }else{
                Check(endingFrames.Count(f=>f.Operation=="probe")==1 && endingFrames.All(f=>f.Operation!="commit") &&
                    QuickReload.Completed==completed && increments==0 && !QuickReload.CanRetry && RunEndFlow.Pending,"cancelled/stale consent authorized retry");
                Check(Tree(Path.Combine(Catalog.RootPath,point.Entry.Id)).SequenceEqual(before) && File.ReadAllBytes(LeaseFile).SequenceEqual(journal),"rejected consent changed archive/lease");
                if(mode=="peer-desync-lease")Check(File.ReadAllBytes(WorkingPath+".backup").SequenceEqual(unknown),"conflicting working backup overwritten");
                else Check(Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(working),"rejected consent changed working files");
                AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[point.Entry]);
            }
            Console.WriteLine($"ENDING-CONSENT mode={mode} explicitPrompts={endingPrompts.Count} probes={endingFrames.Count(f=>f.Operation=="probe")} commits={endingFrames.Count(f=>f.Operation=="commit")} nativeIncrements={increments} completed={QuickReload.Completed-completed} realCodec=true realChoose=true");
        }finally{SynchronizationContext.SetSynchronizationContext(prior);}
    }
}
