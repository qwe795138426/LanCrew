using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanCoop.Mod;

// A witness, not a gameplay digest. No reflection, serialization, IO or heap objects per sample.
// Full world comparison remains mandatory at the coordinator's bounded sampling/commit boundaries.
internal enum OpeningKind { Transition, Setup, TurnStart, Choice, Actions, Play, Outside, Ended }
internal readonly record struct OpeningEvidence(OpeningKind Kind, object? Room, uint Action, uint Hook, long Changes)
{
    internal bool Ready => Kind is OpeningKind.Play or OpeningKind.Outside or OpeningKind.Ended;
}
internal static class ReloadOpening
{
    private static readonly AccessTools.FieldRef<ActionQueueSynchronizer,List<GenericHookGameAction>> Hooks =
        AccessTools.FieldRefAccess<ActionQueueSynchronizer,List<GenericHookGameAction>>("_hookActions");
    private static readonly AccessTools.FieldRef<ActionQueueSynchronizer,List<GameAction>> Deferred =
        AccessTools.FieldRefAccess<ActionQueueSynchronizer,List<GameAction>>("_requestedActionsWaitingForPlayerTurn");
    internal static OpeningEvidence Read()
    {
        var m=RunManager.Instance;var s=m.DebugOnlyGetState();var q=m.ActionQueueSynchronizer;
        var combat=CombatManager.Instance;var room=s?.CurrentRoom;
        if(s==null || q==null || m.IsCleaningUp || m.IsChangingRooms || NGameTransition())return new(OpeningKind.Transition,room,0,0,0);
        var phase=q.CombatState;
        long change=(int)phase;
        // Only tiny fixed-size player/pile collections, never enumerate cards/powers or serialize the world here.
        var players=s.Players;
        bool turnsReady=true;
        for(int i=0;i<players.Count;i++){
            var p=players[i];var pc=p.PlayerCombatState;
            unchecked {
                change=change*31+p.Creature.CurrentHp;change=change*31+p.Gold;
                if(pc!=null){
                    change=change*31+(int)pc.Phase;change=change*31+pc.TurnNumber;
                    change=change*31+pc.Energy;change=change*31+pc.Stars;
                    change=change*31+pc.Hand.Cards.Count;change=change*31+pc.DrawPile.Cards.Count;
                    change=change*31+pc.DiscardPile.Cards.Count;change=change*31+pc.ExhaustPile.Cards.Count;
                    change=change*31+pc.PlayPile.Cards.Count;
                }
            }
            if(!p.Creature.IsDead && combat.IsPartOfPlayerTurn(p) && (pc==null || pc.Phase!=PlayerTurnPhase.Play))turnsReady=false;
            if(combat.IsExecutingCardOrPotionEffect(p))turnsReady=false;
        }
        var choices=m.PlayerChoiceSynchronizer?.ChoiceIds;
        if(choices!=null)for(int i=0;i<choices.Count;i++)unchecked{change=change*31+choices[i];}
        // IsEnding runs native hook enumeration; do not invoke it from a frame probe.
        // With no living primary enemy, wait for the engine's end/transition or a delayed spawn.
        bool livingEnemy=false;
        var enemies=combat.DebugOnlyGetState()?.Enemies;
        if(enemies!=null)for(int i=0;i<enemies.Count;i++){
            var enemy=enemies[i];
            if(enemy.IsAlive && enemy.IsPrimaryEnemy)livingEnemy=true;
            unchecked{change=change*31+enemy.CurrentHp;}
        }
        OpeningKind kind;
        if(ReloadChoices.Pending)kind=OpeningKind.Choice;
        else if(phase==ActionSynchronizerCombatState.PreCombatSetup || combat.IsStarting)kind=OpeningKind.Setup;
        else if(!m.ActionQueueSet.IsEmpty || m.ActionExecutor.IsRunning || Hooks(q).Count!=0 || Deferred(q).Count!=0)kind=OpeningKind.Actions;
        else if(phase==ActionSynchronizerCombatState.NotInCombat){
            // A newly created combat room is NOT an out-of-combat scene; pre-finished rewards and
            // delayed-start event layouts are. An ending combat must drain its native work first.
            kind=combat.IsInProgress || combat.IsStarting ? OpeningKind.Transition :
                room is CombatRoom cr && !cr.IsPreFinished && cr.ShouldCreateCombat ? OpeningKind.Transition :
                room is CombatRoom ? OpeningKind.Ended : OpeningKind.Outside;
        }else if(phase!=ActionSynchronizerCombatState.PlayPhase || !combat.IsInProgress || combat.IsAboutToLose || !livingEnemy ||
            combat.IsEnemyTurnStarted || combat.EndingPlayerTurnPhaseOne || combat.EndingPlayerTurnPhaseTwo || !turnsReady)
            kind=OpeningKind.TurnStart;
        else kind=OpeningKind.Play;
        return new(kind,room,m.ActionQueueSet.NextActionId,q.NextHookId,change);
    }
    private static bool NGameTransition()=>MegaCrit.Sts2.Core.Nodes.NGame.Instance?.Transition.InTransition!=false;
}

// Choice contexts outlive the first PlayPhase. Track only while this SL owns a rebuilt scene.
// Entries are created on native choice events, never from frame polling; old scene callbacks cannot
// remove a new scene's entries. Overflow fails closed until the attempt's bounded timeout.
internal static class ReloadChoices
{
    private static readonly Dictionary<PlayerChoiceContext,bool> Active=[];
    private static int local;
    private static bool overflow;
    internal static bool Pending=>Active.Count!=0 || overflow;
    internal static bool Local=>local!=0;
    internal static void Reset(){Active.Clear();local=0;overflow=false;}
    internal static void Begin(PlayerChoiceContext context,ulong chooser){
        if(!QuickReload.OpeningOwned || Active.ContainsKey(context))return;
        if(Active.Count>=64){overflow=true;return;}
        bool mine=chooser==LanSession.LocalId;Active.Add(context,mine);if(mine)local++;
        ReloadUi.ChoiceAccess(Local);
    }
    internal static void End(PlayerChoiceContext context){
        if(Active.Remove(context,out var mine) && mine)local--;
        if(QuickReload.OpeningOwned)ReloadUi.ChoiceAccess(Local);
    }
}
[HarmonyPatch]
internal static class ReloadChoiceBegun
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods(){
        foreach(var t in new[]{typeof(HookPlayerChoiceContext),typeof(GameActionPlayerChoiceContext),typeof(BlockingPlayerChoiceContext)})
            yield return AccessTools.Method(t,"SignalPlayerChoiceBegun");
    }
    private static void Prefix(PlayerChoiceContext __instance,MegaCrit.Sts2.Core.Entities.Players.Player chooser)
    { if (!RunStorage.Solo && QuickReload.OpeningOwned) ReloadChoices.Begin(__instance,chooser.NetId); }
}
[HarmonyPatch]
internal static class ReloadChoiceEnded
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods(){
        foreach(var t in new[]{typeof(HookPlayerChoiceContext),typeof(GameActionPlayerChoiceContext),typeof(BlockingPlayerChoiceContext)})
            yield return AccessTools.Method(t,"SignalPlayerChoiceEnded");
    }
    private static void Postfix(PlayerChoiceContext __instance){ if (!RunStorage.Solo) ReloadChoices.End(__instance); }
}
// Opening choices use the native choice/resume channel, not RequestEnqueue of player-driven
// combat actions. Keep native hooks/automatic effects running even while the wait mask is hidden.
[HarmonyPatch(typeof(ActionQueueSynchronizer),nameof(ActionQueueSynchronizer.RequestEnqueue))]
internal static class ReloadBlockPlay
{
    internal static bool Allows(GameAction action)=>!QuickReload.InputIsolated || !ActionQueueSet.IsGameActionPlayerDriven(action);
    private static bool Prefix(GameAction action)=>RunStorage.Solo || Allows(action);
}
