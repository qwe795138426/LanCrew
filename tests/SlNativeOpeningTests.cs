using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static bool slSceneTransition;
    static bool SlTransition(ref bool __result){__result=slSceneTransition;return false;}
    static void SlNativeOpeningTests()
    {
        Test("SL real assembly opening evidence: native phases, applicable players, queue, choices, transitions; allocation bound",c=>{
            slFault="ok";SlSetup(c);
            var probe=AccessTools.Method(typeof(ReloadOpening),"Read");var transition=AccessTools.Method(typeof(ReloadOpening),"NGameTransition");
            Hooks.Unpatch(probe,AccessTools.Method(typeof(Tests),nameof(SlOpening)));
            Hooks.Patch(transition,prefix:new HarmonyMethod(typeof(Tests),nameof(SlTransition)));
            var manager=RunManager.Instance;var combat=CombatManager.Instance;
            var turnField=AccessTools.Field(typeof(CombatManager),"_turnState");var prior=turnField.GetValue(combat);
            try{
                var queue=Blank<ActionQueueSynchronizer>();
                AccessTools.Field(queue.GetType(),"_hookActions").SetValue(queue,new List<GenericHookGameAction>());
                AccessTools.Field(queue.GetType(),"_requestedActionsWaitingForPlayerTurn").SetValue(queue,new List<GameAction>());
                var set=Blank<ActionQueueSet>();var executor=Blank<ActionExecutor>();
                AccessTools.PropertySetter(typeof(RunManager),"ActionQueueSynchronizer").Invoke(manager,[queue]);
                AccessTools.PropertySetter(typeof(RunManager),"ActionQueueSet").Invoke(manager,[set]);
                AccessTools.PropertySetter(typeof(RunManager),"ActionExecutor").Invoke(manager,[executor]);
                var state=manager.DebugOnlyGetState()!;var cs=Blank<CombatState>();
                var enemy=Blank<Creature>();AccessTools.Field(typeof(Creature),"_currentHp").SetValue(enemy,10);
                AccessTools.Field(typeof(Creature),"<Side>k__BackingField").SetValue(enemy,CombatSide.Enemy);
                AccessTools.Field(typeof(Creature),"_powers").SetValue(enemy,new List<PowerModel>());
                AccessTools.Field(typeof(CombatState),"_enemies").SetValue(cs,new List<Creature>{enemy});
                AccessTools.PropertySetter(typeof(CombatState),"CurrentSide").Invoke(cs,[CombatSide.Player]);
                var turn=Activator.CreateInstance(turnField.FieldType,[cs])!;turnField.SetValue(combat,turn);
                AccessTools.PropertySetter(turn.GetType(),"IsStarting").Invoke(turn,[false]);
                void Running(bool value)=>AccessTools.PropertySetter(turn.GetType(),"IsInProgress").Invoke(turn,[value]);
                foreach(var player in state.Players){
                    AccessTools.Field(typeof(Creature),"_currentHp").SetValue(player.Creature,30);
                    var pc=Blank<PlayerCombatState>();AccessTools.Field(typeof(PlayerCombatState),"_player").SetValue(pc,player);
                    foreach(var name in new[]{"Hand","DrawPile","DiscardPile","ExhaustPile","PlayPile"})
                        AccessTools.Field(typeof(PlayerCombatState),"<"+name+">k__BackingField").SetValue(pc,new CardPile(Enum.Parse<PileType>(name.Replace("Pile",""))));
                    AccessTools.PropertySetter(typeof(Player),"PlayerCombatState").Invoke(player,[pc]);pc.Phase=PlayerTurnPhase.Play;
                }
                void Phase(ActionSynchronizerCombatState value)=>AccessTools.PropertySetter(typeof(ActionQueueSynchronizer),"CombatState").Invoke(queue,[value]);
                Phase(ActionSynchronizerCombatState.NotInCombat);Running(false);
                Check(ReloadOpening.Read().Kind==OpeningKind.Outside,"noncombat waited for play");
                var room=Blank<CombatRoom>();AccessTools.Field(typeof(CombatRoom),"<ShouldCreateCombat>k__BackingField").SetValue(room,true);
                var rooms=(List<AbstractRoom>)AccessTools.Field(typeof(RunState),"_currentRooms").GetValue(state)!;rooms.Add(room);
                Check(!ReloadOpening.Read().Ready,"not-started combat treated as noncombat");
                AccessTools.Field(typeof(CombatRoom),"_isPreFinished").SetValue(room,true);
                Check(ReloadOpening.Read().Kind==OpeningKind.Ended,"pre-finished rewards waited for play");
                rooms.Clear();Running(true);
                Phase(ActionSynchronizerCombatState.PreCombatSetup);Check(!ReloadOpening.Read().Ready,"precombat ready");
                Phase(ActionSynchronizerCombatState.NotPlayPhase);Check(!ReloadOpening.Read().Ready,"NotPlay ready");
                Phase(ActionSynchronizerCombatState.PlayPhase);Check(ReloadOpening.Read().Ready,"settled native Play refused");
                var first=state.Players[0].PlayerCombatState!;
                foreach(var phase in new[]{PlayerTurnPhase.Start,PlayerTurnPhase.AutoPrePlay,PlayerTurnPhase.AutoPostPlay}){
                    first.Phase=phase;Check(!ReloadOpening.Read().Ready,"player hook/auto phase ready");
                }
                first.Phase=PlayerTurnPhase.Play;
                var extra=(List<Player>)AccessTools.Property(turn.GetType(),"PlayersTakingExtraTurn").GetValue(turn)!;extra.Add(state.Players[0]);
                state.Players[1].PlayerCombatState!.Phase=PlayerTurnPhase.None;
                Check(ReloadOpening.Read().Ready,"nonparticipating extra-turn player blocked");extra.Clear();state.Players[1].PlayerCombatState!.Phase=PlayerTurnPhase.Play;
                var pending=new TaskCompletionSource();AccessTools.Field(typeof(ActionQueueSet),"_queuesEmptyCompletionSource").SetValue(set,pending);
                Check(ReloadOpening.Read().Kind==OpeningKind.Actions,"pending native queue ignored");pending.SetResult();
                slSceneTransition=true;Check(!ReloadOpening.Read().Ready,"scene transition ready");slSceneTransition=false;
                var before=ReloadOpening.Read();first.Phase=PlayerTurnPhase.Start;Check(ReloadOpening.Read()!=before,"phase rollback unchanged");first.Phase=PlayerTurnPhase.Play;
                AccessTools.Field(typeof(Creature),"_currentHp").SetValue(state.Players[0].Creature,29);Check(ReloadOpening.Read()!=before,"delayed health ignored");
                for(int i=0;i<100;i++)ReloadOpening.Read();
                long bytes=GC.GetAllocatedBytesForCurrentThread();for(int i=0;i<2400;i++)ReloadOpening.Read();bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
                Check(bytes==0,"opening evidence allocated per frame: "+bytes);
                Console.WriteLine("NATIVE-EVIDENCE samples=2400 allocatedBytes=0 nativeCombatState=true playerPhases=true noSerialization=true");
            }finally{
                slSceneTransition=false;turnField.SetValue(combat,prior);
                Hooks.Unpatch(transition,AccessTools.Method(typeof(Tests),nameof(SlTransition)));
                Hooks.Patch(probe,prefix:new HarmonyMethod(typeof(Tests),nameof(SlOpening)));
            }
        });
    }
}
