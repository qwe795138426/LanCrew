using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Platform.Null;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static bool SoloScope(ref string __result){__result=Catalog.RootPath;return false;}
    static bool SoloPath(ref string __result){__result=WorkingPath;return false;}
    static int soloCalls,forbiddenCalls;
    static object? soloNative;
    static object? RecordSolo(){soloCalls++;return soloNative;}
    // Replace only game bodies. The production prefixes/postfixes/finalizers installed by
    // the real mod initializer still run, including on pending, cancelled and failed tasks.
    static IEnumerable<CodeInstruction> SoloBody(IEnumerable<CodeInstruction> code,MethodBase __originalMethod){
        var result=((MethodInfo)__originalMethod).ReturnType;
        yield return CodeInstruction.Call(typeof(Tests),nameof(RecordSolo));
        if(__originalMethod.DeclaringType==typeof(CardFactory)){
            // Echo the actual input seen by the native body, without enumerating it.
            yield return new(OpCodes.Pop);
            yield return CodeInstruction.LoadArgument(__originalMethod.GetParameters().Single(p=>p.Name=="cards").Position);
            yield return new(OpCodes.Ret);yield break;
        }
        yield return result==typeof(void)?new(OpCodes.Pop):new(result.IsValueType?OpCodes.Unbox_Any:OpCodes.Castclass,result);
        yield return new(OpCodes.Ret);
    }
    static void ForbidSolo(MethodBase __originalMethod){forbiddenCalls++;throw new Exception("solo entered "+__originalMethod);}
    sealed class MissingRunSlot {
        public int Reads;
        public bool TryGet(RunState state,out object? value){Reads++;value=null;return false;}
    }
    static void SoloInterop(RunManager manager,RunState state){
        var type=typeof(NeuvilletteRunInterop);
        var slot=new MissingRunSlot();
        var settings=AccessTools.Field(type,"_settingsSlot");var difficulty=AccessTools.Field(type,"_difficultySlot");
        var payload=AccessTools.Field(type,"_beginPayload");
        var service=AccessTools.PropertySetter(typeof(RunManager),"NetService");var solo=manager.NetService;
        var setState=AccessTools.PropertySetter(typeof(RunManager),"State");
        object? Call(string name,params object?[] args)=>AccessTools.Method(type,name).Invoke(null,args);
        try {
            settings.SetValue(null,slot);difficulty.SetValue(null,slot);
            Check(Call("KeepSettings",state) is true && Call("KeepDifficulty",state) is true,"solo initialization blocked");
            Call("RequireRunData",manager);
            setState.Invoke(manager,[null]);payload.SetValue(null,typeof(MissingRunSlot));
            object?[] act=[true];
            Check(Call("EarlyAct4",act) is true && act[0] is true && slot.Reads==0,"solo interop accessed LAN data");
            setState.Invoke(manager,[state]);service.Invoke(manager,[Blank<NetHostGameService>()]);
            foreach(var name in new[]{"KeepSettings","KeepDifficulty","RequireRunData"}){
                try { Call(name,name=="RequireRunData"?(object)manager:state);throw new Exception("missing LAN snapshot accepted: "+name); }
                catch(TargetInvocationException ex) when(ex.InnerException is InvalidOperationException){}
            }
            Check(slot.Reads==3,"LAN snapshot checks bypassed");
            Console.WriteLine("PASS optional interop: solo bypass, LAN rejects missing settings, difficulty and room snapshots");
        } finally {
            service.Invoke(manager,[solo]);setState.Invoke(manager,[state]);
            settings.SetValue(null,null);difficulty.SetValue(null,null);payload.SetValue(null,null);
        }
    }
    static async Task SoloKeys(){
        var binding=Sts2LanCoop.Core.ReloadShortcut.Parse("Ctrl+F8");
        Check(SoloShortcut.Matches(binding,8,true,false,false,false) && !SoloShortcut.Matches(binding,8,true,false,false,true) &&
            !SoloShortcut.Matches(null,8,true,false,false,false) && !SoloShortcut.Matches(binding,8,false,false,false,false),"solo chord/off/echo");
        var flow=new SoloTransition();var source=new object();int exits=0,loads=0,warnings=0;
        var wait=new TaskCompletionSource();var limit=TimeSpan.FromSeconds(2);
        Task Exit(){exits++;return wait.Task;}
        Task Resume(){loads++;return Task.CompletedTask;}
        void Warn(string message)=>warnings++;
        var first=flow.Run(source,Exit,Resume,limit,Warn);
        await flow.Run(source,Exit,Resume,limit,Warn);
        Check(flow.Busy && exits==1 && loads==0,"reentered solo exit");wait.SetResult();await first;
        Check(!flow.Busy && loads==1 && warnings==0,"native continue missing");
        await flow.Run(source,()=>throw new IOException(),Resume,limit,Warn);
        await flow.Run(source,Exit,()=>Task.FromException(new InvalidOperationException()),limit,Warn);
        Check(!flow.Busy && warnings==2 && loads==1,"solo fault recovery");
        wait=new();await flow.Run(source,Exit,Resume,TimeSpan.FromMilliseconds(10),Warn);
        Check(!flow.Busy && warnings==3 && loads==1,"solo timeout");
        await flow.Run(source,Exit,Resume,limit,Warn);Check(exits==3,"parallel pending native exit");
        wait.SetResult();await Task.Delay(15);Check(loads==1,"late exit auto-continued");
        await flow.Run(source,Exit,Resume,limit,Warn);Check(loads==2 && !flow.Busy,"retry rejected");
        wait=new();await flow.Run(source,()=>Task.CompletedTask,Exit,TimeSpan.FromMilliseconds(10),Warn);
        wait.SetException(new IOException());Check(warnings==4 && !flow.Busy,"resume timeout");
        var fade=new TaskCompletionSource();
        var delayed=flow.Run(source,()=>Task.CompletedTask,Resume,limit,Warn,()=>fade.Task);
        Check(flow.Busy && loads==2,"continued during native fade");
        fade.SetResult();await delayed;Check(!flow.Busy && loads==3,"settled menu did not resume");
        fade=new();await flow.Run(source,()=>Task.CompletedTask,Resume,TimeSpan.FromMilliseconds(10),Warn,()=>fade.Task);
        fade.SetResult();await Task.Delay(15);Check(!flow.Busy && loads==3 && warnings==5,"late fade resumed");
        await flow.Run(source,()=>Task.CompletedTask,Resume,limit,Warn,()=>Task.FromException(new InvalidOperationException()));
        Check(loads==3 && warnings==6,"invalidated menu resumed");
        Console.WriteLine("PASS solo shortcut: native sequence, repeat, echo/off, faults, fade-in, timeouts, late results, retry");
    }
    static void SoloHooks(){
        SoloKeys().GetAwaiter().GetResult();
        SoloRestartCases().GetAwaiter().GetResult();
        HarmonyMethod Hook(string name)=>new(typeof(Tests),name);
        var manager=RunManager.Instance;
        AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(manager,[Blank<NetSingleplayerGameService>()]);
        var run=endingRun=SaveLibrary.Decode(Payload(1));run.Players.RemoveRange(1,2);
        RunState soloState=null!;TestState(run,ref soloState);
        AccessTools.PropertySetter(typeof(RunManager),"State").Invoke(manager,[soloState]);
        Check(RunStorage.Solo,"not in singleplayer");
        foreach(var method in new[]{AccessTools.PropertyGetter(typeof(RunStorage),"Scope"),AccessTools.PropertyGetter(typeof(LanSession),"Settings"),
            AccessTools.PropertyGetter(typeof(SaveLibrary),"Catalog"),AccessTools.PropertyGetter(typeof(SaveLibrary),"WorkingPath"),
            AccessTools.Method(typeof(ModSyncInventory),"CaptureStartup"),AccessTools.Method(typeof(NativeUi),"Confirm"),
            AccessTools.Method(typeof(NativeUi),"Notice"),AccessTools.Method(typeof(SaveBrowser),"Open"),AccessTools.Method(typeof(SaveLibrary),"FreezeEnding"),
            AccessTools.Method(typeof(NativeUi),"HandleInput"),AccessTools.Method(PluginType,"ChatInput"),
            AccessTools.Method(typeof(RunEndFlow),"Begin"),AccessTools.Method(typeof(RunStorage),"Complete"),
            AccessTools.Method(typeof(RunStorage),"TrackNativeSave"),AccessTools.Method(typeof(RunStorage),"EndNativeSave"),
            AccessTools.Method(typeof(QuickReload),"Request"),AccessTools.Method(typeof(QuickReload),"CheckLoadCancellation")})
            Hooks.Patch(method,prefix:Hook(nameof(ForbidSolo)));
        void Exercise(Type type,string name,object? instance,object?[]? args=null,Type[]? signature=null,object? expected=null){
            var method=AccessTools.Method(type,name,signature)??throw new Exception(name);
            args??=method.GetParameters().Select(p=>p.ParameterType.IsValueType?Activator.CreateInstance(p.ParameterType):null).ToArray();
            Hooks.Patch(method,transpiler:Hook(nameof(SoloBody)));
            var gate=new TaskCompletionSource();
            object?[] results=expected!=null?[expected]:method.ReturnType==typeof(void)?[null]:method.ReturnType==typeof(RunState)?[soloState]:method.ReturnType==typeof(Task<RunState>)?[Task.FromResult<RunState>(null!)]:
                method.ReturnType==typeof(Task)?[gate.Task,Task.CompletedTask,Task.FromCanceled(new(true)),Task.FromException(new IOException("native"))]:
                [System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(method.ReturnType)];
            foreach(var result in results){
                soloNative=result;soloCalls=0;
                var actual=method.Invoke(instance,args);
                Check((method.ReturnType.IsValueType?Equals(actual,result):ReferenceEquals(actual,result))&&soloCalls==1,"native result or call count changed: "+method);
                if(result is Task t && t.IsFaulted)_=t.Exception;
            }
            gate.SetResult();Console.WriteLine("PASS native once, result identity "+method);
        }
        foreach(var name in new[]{"BeforeLoad","AfterLoad","AfterSave"})Hooks.Patch(AccessTools.Method(typeof(SharedUnlocks),name),prefix:Hook(nameof(ForbidSolo)));
        foreach(var name in new[]{"LoadProgress","SaveProgress"})Exercise(typeof(ProgressSaveManager),name,Blank<ProgressSaveManager>());
        Exercise(typeof(RunSaveManager),"SaveRun",Blank<RunSaveManager>(),[run,false],[typeof(SerializableRun),typeof(bool)]);
        Exercise(typeof(SaveManager),"SaveRun",Blank<SaveManager>());
        Exercise(typeof(SaveManager),"IncrementNumReloads",Blank<SaveManager>(),[run,NetGameType.Singleplayer,true]);
        // A stale LAN activity flag must not win over the current native solo service.
        AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);
        Check(RunStorage.Solo && LanSession.Active && !QuickReload.Busy,"stale LAN fixture");
        var hostSetter=AccessTools.PropertySetter(typeof(LanSession),"HostedService");
        hostSetter.Invoke(null,[Blank<NetHostGameService>()]);
        try {
            var save=AccessTools.Method(typeof(SaveManager),"SaveRun");
            var gate=new TaskCompletionSource();soloNative=gate.Task;soloCalls=0;
            var returned=save.Invoke(Blank<SaveManager>(),[null,false]);
            Check(soloCalls==1 && ReferenceEquals(returned,gate.Task),"stale LAN host swallowed native solo SaveRun");
            gate.SetResult();Console.WriteLine("PASS stale LAN host: native solo SaveRun still runs exactly once");
        } finally {hostSetter.Invoke(null,[null]);}
        var platform=Blank<NullPlatformUtilStrategy>();
        Exercise(typeof(NullPlatformUtilStrategy),"GetLocalPlayerId",platform,expected:42UL);
        Exercise(typeof(NullPlatformUtilStrategy),"GetPlayerName",platform,[LanSession.LocalId],expected:"native name");
        int enumerations=0;
        IEnumerable<CardModel> LazyCards(){enumerations++;yield break;}
        var cards=LazyCards();
        Exercise(typeof(CardFactory),nameof(CardFactory.GetDistinctForCombat),null,
            [soloState.Players.Single(),cards,1,Blank<MegaCrit.Sts2.Core.Random.Rng>()],expected:cards);
        Check(enumerations==0,"card input eagerly enumerated");
        Hooks.Patch(AccessTools.Method(typeof(LanStateTrace),"Record"),prefix:Hook(nameof(ForbidSolo)));
        Exercise(typeof(RunManager),"GenerateRooms",manager);
        Console.WriteLine("PASS stale LAN: lazy card input untouched, no room trace");
        SoloInterop(manager,soloState);
        Exercise(typeof(Cmd),"WaitInternal",null);
        Exercise(typeof(CombatStateSynchronizer),"WaitForSync",Blank<CombatStateSynchronizer>());
        Exercise(typeof(RunManager),"Launch",manager);
        var pause=Blank<NPauseMenu>();
        foreach(var method in new[]{"OnSubmenuOpened","OnGiveUpButtonPressed","OnDisconnectButtonPressed","OnSaveAndQuitButtonPressed"})Exercise(typeof(NPauseMenu),method,pause);
        Exercise(typeof(NGameOverScreen),"OnMainMenuButtonPressed",Blank<NGameOverScreen>());
        Exercise(typeof(NGame),"_Input",Blank<NGame>(),[Blank<Godot.InputEventKey>()]);
        Exercise(typeof(NGame),"ReturnToMainMenu",Blank<NGame>());
        Exercise(typeof(NGame),"StartNewSingleplayerRun",Blank<NGame>());
        CheckSoloRestartHandoff(soloState);
        Exercise(typeof(NSingleplayerSubmenu),"_Ready",Blank<NSingleplayerSubmenu>());
        foreach(var method in new[]{"RefreshButtons","OnContinueButtonPressed","AbandonRun"})Exercise(typeof(NMainMenu),method,Blank<NMainMenu>());
        for(int i=0;i<240;i++)ReloadUi.CheckHotkey();
        ReloadCommand.Request();
        AccessTools.PropertySetter(PluginType,"ChatEditing").Invoke(null,[true]);
        object?[] args=[true];
        Check(AccessTools.Method(typeof(RitsuNetworkInterop),"AllowShortcut").Invoke(null,args) is true && args[0] is true,"stale chat blocked external hotkey");
        AccessTools.PropertySetter(PluginType,"ChatEditing").Invoke(null,[false]);
        AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[false]);
        // Progress can load before a game service exists and after it is removed.
        AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(manager,[null]);
        foreach(var name in new[]{"LoadProgress","SaveProgress"}){
            var native=AccessTools.Method(typeof(ProgressSaveManager),name);
            soloNative=native.ReturnType==typeof(void)?null:System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(native.ReturnType);
            soloCalls=0;
            native.Invoke(Blank<ProgressSaveManager>(),native.GetParameters().Select(p=>p.ParameterType.IsValueType?Activator.CreateInstance(p.ParameterType):null).ToArray());
            Check(soloCalls==1,"start/exit progress not native");
        }
        AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(manager,[Blank<NetSingleplayerGameService>()]);
        Console.WriteLine("PASS no-service startup/exit: progress bypasses LAN unlock hooks");
        for(int i=0;i<240;i++)ReloadUi.CheckHotkey();
        ReloadCommand.Request();
        Console.WriteLine("PASS solo ignores LAN polling and direct LAN SL, including stale LAN flag");

        // Keep OnEnded's original branch and both LanCrew patches; stop only at the
        // single-player delete boundary. No profile, engine I/O, statistics or telemetry.
        var end=AccessTools.Method(typeof(RunManager),"OnEnded");
        var delete=PatchProcessor.GetOriginalInstructions(end).Select(i=>i.operand).OfType<MethodInfo>()
            .Single(m=>m.DeclaringType==typeof(SaveManager)&&m.Name.StartsWith("DeleteCurrent")&&!m.Name.Contains("Multiplayer"));
        Hooks.Patch(delete,transpiler:Hook(nameof(SoloBody)));
        Hooks.Patch(AccessTools.Method(typeof(SaveManager),"DeleteCurrentMultiplayerRun"),prefix:Hook(nameof(ForbidSolo)));
        Hooks.Patch(AccessTools.Method(typeof(RunManager),"ToSave"),prefix:Hook(nameof(SaveFromScene)));
        Hooks.Patch(end,transpiler:Hook(nameof(EndingEffects)));
        AccessTools.Field(typeof(SaveManager),"_mockInstance").SetValue(null,Blank<SaveManager>());
        MegaCrit.Sts2.Core.Context.LocalContext.NetId=1;
        foreach(var scenario in new[]{"victory","defeat","abandon"}){
            void Set(string name,bool value)=>AccessTools.PropertySetter(typeof(RunManager),name).Invoke(manager,[value]);
            AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[scenario=="defeat"]);
            Set("ShouldSave",true);Set("HasRunEnded",false);Set("IsAbandoned",scenario=="abandon");
            AccessTools.Field(typeof(RunManager),"_runHistoryWasUploaded").SetValue(manager,false);
            soloCalls=0;soloNative=null;
            Check(ReferenceEquals(manager.OnEnded(scenario=="victory").run,run)&&soloCalls==1&&!RunEndFlow.Pending,"native ending changed: "+scenario);
            Console.WriteLine($"PASS native OnEnded {scenario}, {delete.Name} once, same run, no decision");
        }
        Check(forbiddenCalls==0,"solo entered a forbidden hook");
    }
    static void SoloEntryTests(){
        Test("legacy solo catalog and native pair untouched by completion",root=>{
            var run=SaveLibrary.Decode(Payload(1));run.Players.RemoveRange(1,2);
            var main=Path.Combine(root.RootPath,"current_run.save");
            File.WriteAllText(main,"{broken");File.WriteAllText(main+".backup","backup");
            Directory.CreateDirectory(Path.Combine(root.RootPath,"solo"));File.WriteAllText(Path.Combine(root.RootPath,"solo","legacy"),"old");
            var before=ByteTree(root.RootPath);
            RunStorage.Complete(run,true,true,"abandoned");RunEndFlow.Begin(run);
            RunStorage.RemoveWorking(root,main,"test");Fails<ArgumentException>(()=>RunStorage.PathFor(false));
            Check(!RunEndFlow.Pending,"solo defeat pending");ExactTree(root.RootPath,before,"legacy material changed");
        });
    }
}
