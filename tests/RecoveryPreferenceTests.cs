using HarmonyLib;
using LanCrew;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using System.Reflection;
using System.Runtime.CompilerServices;

public class RestartBoundary:DispatchProxy
{
    public readonly List<string> Calls=[];
    protected override object? Invoke(MethodInfo? method,object?[]? args){
        Calls.Add(method!.Name);
        return method.Name switch{
            "get_Type"=>NetGameType.Host,"get_IsConnected"=>true,
            "SendMessage" or "SeedChanged" or "AscensionChanged"=>null,
            _=>throw new Exception("Unexpected native call "+method.Name)
        };
    }
}
static partial class Tests
{
    static TaskCompletionSource<bool>? countdownReply;
    static int countdownShows;
    static bool ShowCountdown(ref Task<bool> __result){
        __result=countdownReply!.Task;Interlocked.Increment(ref countdownShows);return false;
    }
    static string? mountedDecision, dismissedDecision;
    static void MountDecision(string key)=>Volatile.Write(ref mountedDecision,key);
    static void DismissDecision(string name)=>dismissedDecision=name;
    static void RecoveryPreferenceTests(){
        Test("room teardown retires only its root decision prompt before delayed answer; next decision survives",c=>{
            ActiveEntry=Save(c);confirms=exits=notifyCalls=writes=0;
            var confirm=AccessTools.Method(typeof(Tests),nameof(Confirm));
            var dismiss=AccessTools.Method(typeof(NativeUi),nameof(NativeUi.Dismiss));
            Hooks.Patch(confirm,postfix:new HarmonyMethod(typeof(Tests),nameof(MountDecision)));
            Hooks.Patch(dismiss,prefix:new HarmonyMethod(typeof(Tests),nameof(DismissDecision)));
            try{
                Task Start(TaskCompletionSource<bool> gate){
                    mountedDecision=null;answer=gate.Task;
                    var task=Invoke<Task>("Decide",true,RestartMode("None"),null);
                    WaitDialog(()=>Volatile.Read(ref mountedDecision)!=null || task.IsCompleted);
                    Check(mountedDecision!=null && !task.IsCompleted,"missing confirmation");return task;
                }
                for(int i=0;i<24;i++){
                    var old=new TaskCompletionSource<bool>();var pending=Start(old);var key=mountedDecision;
                    dismissedDecision=null;Invoke("ClearSession");Invoke("NewSession");
                    Check(dismissedDecision==key && key!="CrewPrompt",$"root decision still mounted or shared: prompt={key}, dismissed={dismissedDecision??"none"}");
                    var fresh=new TaskCompletionSource<bool>();var active=Start(fresh);
                    old.SetResult(true);pending.GetAwaiter().GetResult();
                    Check(Plugin.Deciding && !active.IsCompleted && dismissedDecision!=mountedDecision,"old completion affected new prompt");
                    fresh.SetResult(false);active.GetAwaiter().GetResult();
                    Check(!Plugin.Deciding && writes==0 && notifyCalls==0 && exits==0,"stale consent escaped into exit");
                }
                Console.WriteLine("PASS 24 root prompt retire/reenter cycles; stale yes and fresh cancel, zero backup, notification or exit");
            }finally{
                answer=null;Hooks.Unpatch(confirm,HarmonyPatchType.Postfix,Hooks.Id);Hooks.Unpatch(dismiss,HarmonyPatchType.Prefix,Hooks.Id);
            }
        });
        Test("recovery defaults off, generation, restored peer, clock gap, cancel and one deadline",c=>{
            var host=Field<object>("watched");
            Check(!Field<bool>("autoRebuild"),"default consent");
            var lost=new Plugin.Interruption(2,3,"A",4,10,true);
            Check(lost.Current(2,3,"A",4,false) && !lost.Current(3,3,"A",4,false) && !lost.Current(2,4,"A",4,false) &&
                !lost.Current(2,3,"B",4,false) && !lost.Current(2,3,"A",5,false) && !lost.Current(2,3,"A",4,true),"stale interruption");
            SetField("autoRebuild",true);SetField("interruption",lost);Invoke("Unwatch");SetField("watched",host);
            Check(!Field<bool>("autoRebuild") && Field<object?>("interruption")==null,"permission survived leave");
            foreach(int cancel in new[]{0,99,100,101}){
                var clock=new Plugin.Countdown(0);
                for(int i=0;i<100;i++)Check(clock.Advance(i*100,i!=cancel)==(i<cancel),"canceled countdown resumed");
                Check(!clock.Advance(10000,cancel!=100) && clock.Approved==(cancel>100),"deadline race");
                Check(!clock.Advance(10100,true),"late deadline");
            }
            var gap=new Plugin.Countdown(0);Check(!gap.Advance(10001,true)&&!gap.Approved,"suspend skipped consent");
        });
        Test("manual/timed rebuild and real restarts share Open; notification strictly after backup, before exit",unused=>{
            var code=PatchProcessor.GetOriginalInstructions(AccessTools.AsyncMoveNext(AccessTools.Method(PluginType,"Decide")));
            int At(Type t,string name)=>code.FindIndex(i=>i.Calls(AccessTools.Method(t,name)));
            var backup=At(PluginType,"Backup");var notify=At(typeof(RoomDeparture),"Notify");
            var leave=At(typeof(MegaCrit.Sts2.Core.Nodes.NGame),"ReturnToMainMenu");var open=At(typeof(LanSession),"Open");
            Check(backup>=0 && notify>backup && leave>notify && open>leave,"missing or misplaced host notice");
            Check(PatchProcessor.GetOriginalInstructions(AccessTools.Method(typeof(LanSession),"Host")).Any(i=>i.Calls(AccessTools.Method(typeof(LanSession),"Open"))),"different resume path");
        });
        Test("host decision and ordinary pause exit are mutually exclusive; missing receipts keep backup (saved rebuild / same / random)",c=>{
            var entry=ActiveEntry=Save(c);var original=c.ReadPayload(entry);
            var previousHost=LanSession.HostedService;var previousActive=LanSession.Active;
            AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[Blank<NetHostGameService>()]);
            AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);
            OrdinaryExitHarness(true);
            try {
                foreach(var mode in new[]{"None","Same","Random"}){
                    confirms=exits=notifyCalls=0;notice=null;deliveryGate=new();
                    var pending=Invoke<Task>("Decide",true,RestartMode(mode),null);WaitDialog(()=>Volatile.Read(ref notifyCalls)==1 || pending.IsCompleted);
                    Check(notifyCalls==1 && !pending.IsCompleted && exits==0 && confirms==1 && announcedRestart==(mode!="None") && Vault(c).List().Count>0,"host did not wait after backup");
                    ordinarySaves=ordinaryExits=0;
                    Check(!PressSaveExit() && ordinarySaves==0 && ordinaryExits==0 && Plugin.Deciding,"ordinary exit bypassed active rebuild/restart decision");
                    deliveryGate.SetException(new IOException("未收到队友通知回执"));pending.GetAwaiter().GetResult();
                    Check(exits==0 && notice?.Contains("回执")==true && c.ReadPayload(entry).SequenceEqual(original),"missing receipt allowed exit or overwrote source");
                }
                ordinarySave=new();ordinarySaves=ordinaryExits=confirms=exits=notifyCalls=writes=0;
                Check(!PressSaveExit() && SaveExitGuard.Busy && ordinarySaves==1 && ordinaryExits==0,"ordinary exit did not hold saving guard");
                foreach(var mode in new[]{"None","Same","Random"})Invoke<Task>("Decide",true,RestartMode(mode),null).GetAwaiter().GetResult();
                Check(!Plugin.Deciding && confirms==0 && writes==0 && notifyCalls==0 && exits==0 && c.ReadPayload(entry).SequenceEqual(original),
                    "rebuild/restart started while ordinary exit awaited save");
                Check(!PressSaveExit() && ordinarySaves==1,"duplicate ordinary exit started another save");
                ordinarySave.SetResult(null!);WaitDialog(()=>!SaveExitGuard.Busy);
                Check(ordinaryExits==1 && notifyCalls==0,"ordinary exit lost ownership or became rebuild");
                Console.WriteLine("PASS Decide/pause-exit exclusion in both orders: pending notices block ordinary quit; ordinary save wait blocks rebuild/same/random before confirmation or backup; duplicate click exits once");
            }finally{
                ordinarySave?.TrySetResult(null!);ordinarySave=null;deliveryGate=null;OrdinaryExitHarness(false);
                AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[previousHost]);
                AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[previousActive]);
            }
        });
        Test("Decide routes only opted-in loss to countdown; cancellation, new session and revision invalidate late result",c=>{
            ActiveEntry=Save(c);confirms=writes=exits=countdownShows=0;
            var boundaries=new[]{"StillMissing","CanRecover","CountDown"};
            foreach(var name in boundaries)Hooks.Patch(AccessTools.Method(PluginType,name),
                prefix:new HarmonyMethod(typeof(Tests),name=="CountDown"?nameof(ShowCountdown):nameof(Valid)));
            try{
                var lost=new Plugin.Interruption(1,2,"room",3,4,false);
                SetField("interruption",lost);answer=Task.FromResult(false);
                Decide("Recover").GetAwaiter().GetResult();
                Check(confirms==1 && countdownShows==0 && exits==0,"default bypass");
                SetField("autoRebuild",true);SetField("interruption",lost with {Automatic=true});
                for(int i=1;i<=3;i++){
                    countdownReply=new();var pending=Decide("Recover");WaitDialog(()=>countdownShows==i);
                    if(i==2)Invoke("NewSession");
                    if(i==3)ActiveEntry=Save(c,2,ActiveEntry);
                    countdownReply.SetResult(i!=1);pending.GetAwaiter().GetResult();
                    Check(!Plugin.Deciding && confirms==1 && writes==0 && exits==0,"late approval escaped");
                }
            }finally{
                foreach(var name in boundaries)Hooks.Unpatch(AccessTools.Method(PluginType,name),HarmonyPatchType.Prefix,Hooks.Id);
                countdownReply=null;answer=null;SetField("autoRebuild",false);SetField("interruption",null);
            }
        });
        Test("disconnect backup failure stops automatic flow, manual retry retains confirmation",c=>{
            var e=ActiveEntry=Save(c);var connection=Field<long>("connection");
            var saved=Invoke<Task<RunEntry?>>("Checkpoint",connection,e,Task.FromException(new IOException("pending fault"))).GetAwaiter().GetResult();
            Check(saved==null && Vault(c).List().Count==1,"pending error used an unverified revision");
            SetField("pendingPrompt",new Plugin.Interruption(connection,1,"old",0,2,true));
            confirms=exits=0;answer=Task.FromResult(false);
            try {Decide("Same").GetAwaiter().GetResult();Decide("Random").GetAwaiter().GetResult();
                Invoke<Task>("Decide",true,RestartMode("None"),null).GetAwaiter().GetResult();}
            finally{answer=null;}
            Check(Field<object?>("pendingPrompt")==null && confirms==3 && exits==0 && c.Read(e.Id).Revision==e.Revision,"manual cancel");
        });
        Test("same/random local-only restart preferences, locked/missing character and difficulty fallback",c=>{
            var e=ActiveEntry=Save(c);var seed=Invoke<string>("SavedSeed",c.ReadPayload(e));
            var run=SaveLibrary.Decode(c.ReadPayload(e));run.Ascension=6;run.Players.Reverse();
            run.Players.Single(p=>p.NetId==1).CharacterId=new ModelId("CHARACTER","IRONCLAD");
            var settings=new LanSettings{PlayerId=e.Owner,HostPort=2777,ShareMods=true,ExternalEndpoint="example.invalid:2777"};
            Fails<IOException>(()=>RestartPreferences.Capture(e,run,settings,"DIFFERENT"));
            foreach(var selected in new[]{seed,null}){
                var plan=RestartPreferences.Capture(e,run,settings,selected);
                Check(plan.Name==e.Name&&plan.Port==2777&&plan.ShareMods&&plan.Seed==selected&&plan.Character!.Contains("IRONCLAD"),"wrong identity/room/seed");
                plan.RequireSettings(settings);int changes=0;
                for(int mask=0;mask<32;mask++){
                    bool Bit(int bit)=>(mask&(1<<bit))!=0;
                    Check(plan.Eligible(plan.Character,Bit(0),Bit(1),Bit(2),Bit(3),Bit(4))==(mask==19),"lock/visibility bypass");
                }
                Check(!plan.Eligible("GUEST",true,true,false,false,true),"wrong character");
                Check(plan.Apply(true,()=>true,()=>6,l=>{changes++;return l==6;})==""&&changes==1,"legal preference");
                var fallback=plan.Apply(true,()=>false,()=>5,_=>throw new Exception("exceeded shared max"));
                Check(fallback.Contains("未解锁")&&fallback.Contains("进阶"),"silent fallback");
                Check((plan with{Custom=true,Character=null}).Apply(true,()=>throw new Exception(),()=>10,_=>false).Contains("特殊规则"),"custom fallback");
                Check(plan.Apply(false,()=>throw new Exception(),()=>throw new Exception(),_=>throw new Exception()).Contains("不兼容"),"wrong lobby");
                settings.ShareMods=false;Fails<IOException>(()=>plan.RequireSettings(settings));settings.ShareMods=true;
                settings.PlayerId++;Fails<IOException>(()=>plan.RequireSettings(settings));settings.PlayerId--;
            }
        });
        Test("real native seed and ascension sync; failed host disconnect and seed retry",c=>{
            var lobby=(StartRunLobby)RuntimeHelpers.GetUninitializedObject(typeof(StartRunLobby));
            var net=DispatchProxy.Create<INetGameService,RestartBoundary>();
            var listener=DispatchProxy.Create<IStartRunLobbyListener,RestartBoundary>();
            AccessTools.Field(typeof(StartRunLobby),"<NetService>k__BackingField").SetValue(lobby,net);
            AccessTools.Field(typeof(StartRunLobby),"<LobbyListener>k__BackingField").SetValue(lobby,listener);
            // Do not access the game's progress store.
            Hooks.Patch(AccessTools.Method(typeof(StartRunLobby),"UpdatePreferredAscension"),prefix:new HarmonyMethod(typeof(Tests),nameof(OutsideEditor)));
            lobby.SetSeed("TESTSEED");Plugin.CheckSeed("TESTSEED",lobby.Seed);lobby.SyncAscensionChange(5);
            Check(lobby.Ascension==5 && ((RestartBoundary)listener).Calls.SequenceEqual(["SeedChanged","AscensionChanged"]),"native notification");
            Fails<IOException>(()=>Plugin.CheckSeed("TESTSEED","changed"));Fails<IOException>(()=>Invoke("RequireSeed",""));
            var failed=DispatchProxy.Create<INetHostGameService,InertHost>();LanSession.AbortHost(failed,-1);
            Check(((InertHost)failed).Disconnects==1,"host failure not disconnected");
            // Use the actual standard screen listener: its SeedChanged callback is unimplemented.
            var screen=(NCharacterSelectScreen)RuntimeHelpers.GetUninitializedObject(typeof(NCharacterSelectScreen));
            GC.SuppressFinalize(screen);
            AccessTools.Field(typeof(StartRunLobby),"<LobbyListener>k__BackingField").SetValue(lobby,screen);
            AccessTools.Field(typeof(StartRunLobby),"<GameMode>k__BackingField").SetValue(lobby,GameMode.Standard);
            AccessTools.Field(typeof(StartRunLobby),"<Players>k__BackingField").SetValue(lobby,new List<StartRunLobbyPlayer>{new(){id=1}});
            RestartPreferences.InitializeSeed(lobby,"RETRY");Plugin.CheckSeed("RETRY",lobby.Seed);
            lobby.Players.Add(new(){id=2});Fails<IOException>(()=>RestartPreferences.InitializeSeed(lobby,"NEW"));
            Plugin.CheckSeed("RETRY",lobby.Seed);
            Console.WriteLine("PASS native standard NCharacterSelectScreen seed listener, guest-present rejection");
        });
    }
}
