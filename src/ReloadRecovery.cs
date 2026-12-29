using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

namespace LanCrew;
public static partial class Plugin
{
    // A one-shot capability for this failed host, not a global "latest save" shortcut.
    internal sealed class ReloadRecoveryTicket(RunCatalog catalog,RunEntry copy,ulong owner,long generation,int lanGeneration,string scope,string path,string environment)
    {
        internal readonly RunCatalog Catalog=catalog;
        internal readonly RunEntry Copy=copy;
        internal readonly ulong Owner=owner;
        internal readonly long Generation=generation;
        internal readonly int LanGeneration=lanGeneration;
        internal readonly string Scope=scope,Path=path,Environment=environment;
        internal readonly string HostRoom=AdmissionTransport.Session;
        internal string? Room;
        internal WorkingSaveLease.Pair? Pair;
        internal bool Used;
    }
    private static readonly System.Reflection.FieldInfo RecoveryGenerationField=AccessTools.Field(typeof(LanSession),"_generation");
    private static int RecoveryGeneration()=>(int)RecoveryGenerationField.GetValue(null)!;
    internal static readonly AsyncLocal<Action?> ReloadRecoveryCheck=new();
    internal static ReloadRecoveryTicket? PinReloadRecovery(INetGameService service,RunEntry? copy)
    {
        if(copy==null || service is not NetHostGameService || !ReferenceEquals(service,LanSession.HostedService) ||
            !Active || LanSession.LocalId!=1 || copy.Owner!=Settings.PlayerId)return null;
        // A missing cache value is not a different environment. Bind the recovery
        // ticket to the protected copy, then revalidate it against live evidence.
        var digest=ModSyncInventory.LastEnvironment;
        if(digest.Length==0)digest=copy.ModEnvironment;
        return new(Catalog,copy,Settings.PlayerId,session,RecoveryGeneration(),RunStorage.Scope,SaveLibrary.WorkingPath,digest);
    }
    private static void RecoveryIdentity(ReloadRecoveryTicket t,ref string reason)
    {
        const string stale="恢复入口已过期或房主、目录、会话、环境已变化。请从存档管理核对恢复点。";
        reason="owner";if(t.Owner!=Settings.PlayerId)throw new IOException(stale);
        reason="session";if(t.Generation!=session)throw new IOException(stale);
        reason="generation";if(t.LanGeneration!=RecoveryGeneration())throw new IOException(stale);
        reason="catalog";if(t.Catalog.RootPath!=Catalog.RootPath)throw new IOException(stale);
        reason="scope";if(t.Scope!=RunStorage.Scope)throw new IOException(stale);
        reason="path";if(t.Path!=SaveLibrary.WorkingPath)throw new IOException(stale);
        reason="environment";if(t.Environment!=ModSyncInventory.LastEnvironment)throw new IOException(stale);
        reason="active";if(Active)throw new IOException(stale);
        reason="host";if(LanSession.HostedService!=null)throw new IOException(stale);
        reason="client";if(LanSession.ClientService!=null)throw new IOException(stale);
        reason="idle";RunStorage.RequireIdle();
    }
    private static void RecoveryRefused(string reason)=>
        NetworkDiagnosis.Advisory(()=>Console.Error.WriteLine("[LanCrew] SL recovery refused reason="+reason));
    internal static void SealReloadRecovery(ReloadRecoveryTicket t)
    {
        var reason="identity";
        try {
            RecoveryIdentity(t,ref reason);
            reason="room";
            var exit=LanSession.LastHostExit;
            if(exit.From!=t.HostRoom || exit.To!=AdmissionTransport.Session)throw new IOException("恢复会话已变化，请重新核对。");
            reason="slot";
            var lease=RunStorage.Lease;
            if(lease.Exists)throw new IOException("工作槽尚未安全归还，请先从存档管理处理保护记录。");
            reason="inspect";
            t.Pair=lease.Inspect().Hashes;t.Room=exit.To;
        }catch{RecoveryRefused(reason);throw;}
        CheckReloadRecovery(t);
    }
    internal static void CheckReloadRecovery(ReloadRecoveryTicket t)
    {
        var reason="identity";
        try {
            RecoveryIdentity(t,ref reason);
            const string changed="恢复会话或工作槽发生变化，请重新核对。";
            reason="room";if(t.Room==null || t.Room!=AdmissionTransport.Session)throw new IOException(changed);
            reason="pair";if(t.Pair!=RunStorage.Lease.Inspect().Hashes)throw new IOException(changed);
            reason="slot";if(RunStorage.Lease.Exists)throw new IOException(changed);
            const string invalid="恢复点已变化或不可续玩。";
            reason="copy";var vault=Vault(t.Catalog);var copy=vault.Read(t.Copy.Id);
            reason="revision";if(!RunCatalog.SameRevision(copy,t.Copy))throw new IOException(invalid);
            reason="favorite";if(!Favorite(vault,copy))throw new IOException(invalid);
            reason="retired";if(vault.IsRetired(copy.Id,Source(copy)))throw new IOException(invalid);
            reason="archived";if(Archived(vault,copy))throw new IOException(invalid);
            reason="mods";RunStorage.ValidateEnvironment(copy);
            reason="payload";var bytes=SaveBrowse.ReadCheckedPayload(vault,copy);
            reason="snapshot";var run=ValidateSnapshot(copy,bytes);
            reason="ended";
            if(run.WinTime!=0 || run.Players.All(p=>p.CurrentHp<=0))throw new IOException("恢复点已结束，不能普通续玩。");
        }catch{RecoveryRefused(reason);throw;}
    }
    internal static async Task RecoverReload(ReloadRecoveryTicket t)
    {
        if(t.Used || dialog)return;
        t.Used=true;
        var op=decision=new Decision();
        try {
            CheckReloadRecovery(t);
            var yes=await Ask(NGame.Instance!,"从 SL 恢复点普通续玩？",
                "保留独立恢复点，另建续玩副本。确认后走普通续玩及工作槽校验；队友必须手动加入并确认角色。取消不会写档或建房。","确认并普通续玩");
            if(!yes)return;
            if(decision!=op)throw new OperationCanceledException();
            CheckReloadRecovery(t); // consent never authorizes a replacement target
            var restored=Restore(t.Catalog,t.Copy,t.Owner);
            void CheckTarget(){
                if(decision!=op)throw new OperationCanceledException();
                CheckReloadRecovery(t);RequireCurrent(t.Catalog,restored);RequireOpen(t.Catalog,restored);
                var target=SaveLibrary.ValidateTarget(restored);
                if(Source(restored)!=Source(t.Copy) || !target.Bytes.AsSpan().SequenceEqual(SaveBrowse.ReadCheckedPayload(Vault(t.Catalog),t.Copy)))
                    throw new IOException("恢复副本来源不符。");
            }
            CheckTarget();op.Leaving=true; // normal LanSession.Begin retires the old UI decision, not this approved open
            await OpenReloadRecovery(restored,CheckTarget,op.Stop.Token);
        }catch(OperationCanceledException){}
        catch(Exception ex){
            Console.Error.WriteLine("[LanCrew] SL ordinary recovery refused: "+ex.GetType().Name);
            ReloadUi.Notice("普通续玩恢复未完成；恢复副本仍保留。请从存档管理核对身份、环境和工作槽后重试。");
        }finally{FinishDecision(op);}
    }
    private static bool RecoveryMenuAvailable(NMultiplayerSubmenu menu)=>GodotObject.IsInstanceValid(menu) && menu.IsVisibleInTree() && !menu.IsQueuedForDeletion();
    private static async Task<NMultiplayerSubmenu> RecoveryMenu()
    {
        var game=NGame.Instance!;
        if(game.MainMenu==null || game.Transition.InTransition)throw new IOException("请等待返回主菜单。");
        var stack=game.MainMenu.SubmenuStack;var menu=stack.GetSubmenuType<NMultiplayerSubmenu>();stack.Push(menu);
        await game.ToSignal(game.GetTree(),SceneTree.SignalName.ProcessFrame);
        return menu;
    }
    private static async Task OpenReloadRecovery(RunEntry target,Action check,CancellationToken stop)
    {
        check();var menu=await RecoveryMenu();check();
        if(!RecoveryMenuAvailable(menu))throw new OperationCanceledException();
        var owner=Settings.PlayerId;var root=Catalog.RootPath;var scope=RunStorage.Scope;var environment=ModSyncInventory.LastEnvironment;
        var nextGeneration=RecoveryGeneration()+1;var nextSession=session+1;
        NetHostGameService? opened=null;
        ReloadRecoveryCheck.Value=check;
        try {
            // Existing ordinary continuation validates the target, inventory and exact working pair.
            // Its asynchronous waits also invoke our capability check before any slot acquisition.
            opened=await LanSession.Open(menu,null,target,stop:stop);
            if(owner!=Settings.PlayerId || root!=Catalog.RootPath || scope!=RunStorage.Scope || environment!=ModSyncInventory.LastEnvironment ||
                session!=nextSession || RecoveryGeneration()!=nextGeneration || !ReferenceEquals(opened,LanSession.HostedService) ||
                !Active || LanSession.LocalId!=1 || LanSession.ClientService!=null || LanSession.ResumeEntry is not {} resumed || !RunCatalog.SameRevision(resumed,target))
                throw new IOException("普通续玩返回时会话或目标已变化。");
            RequireCurrent(Catalog,target);RequireOpen(Catalog,target);var selected=SaveLibrary.ValidateTarget(target);
            if(AdmissionTransport.Saved is not {} saved || saved.CheckFailed || saved.Environment!=environment ||
                saved.Checkpoint!=SavedLobby.Digest(SaveLibrary.Decode(selected.Bytes)))throw new IOException("普通续玩会话保存点不符。");
            if(RunStorage.Slot is not {Exists:true} slot || slot.WorkingPath!=SaveLibrary.WorkingPath || slot.HasConflict())throw new IOException("普通续玩工作槽校验失败。");
        }catch {
            if(opened!=null && ReferenceEquals(opened,LanSession.HostedService) && RecoveryGeneration()==nextGeneration)LanSession.AbortHost(opened,nextGeneration);
            throw;
        }finally{ReloadRecoveryCheck.Value=null;}
    }
}
