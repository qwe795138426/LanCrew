using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using System.Text.Json;
namespace LanCrew;
public static partial class Plugin {
    sealed class Decision { public bool Leaving; public string? Prompt; public readonly CancellationTokenSource Stop=new(); }
    static Decision? decision;
    static bool dialog=>decision!=null;
    internal static bool Deciding=>dialog;
    internal sealed record PeerRequest(string Name, Action RequireCurrent, Action Decline, bool Diverged=false)
    {
        internal Action Bind(){
            var generation=reloadPolicyGeneration;
            var policy=(options.AllowPeerReload,options.ConfirmEvery);
            return ()=>{
                if(generation!=reloadPolicyGeneration || policy!=(options.AllowPeerReload,options.ConfirmEvery))throw new IOException("快速 SL 设置已变更，请重新申请。");
                RequireCurrent();
            };
        }
    }
    internal static Task RequestPeerReload(PeerRequest request)=>Decide(false,Restart.None,request);
    static long session;
    static void InvalidateApproval(){
        if(decision is not {Leaving:false} op)return;
        decision=null;
        QuickReload.CancelForRecovery(op.Stop);
        // Confirm is mounted on the tree root, not the retiring HUD. Never dismiss
        // history, recovery or a replacement decision sharing the same tree.
        if(op.Prompt is {} prompt)Guard(()=>NativeUi.Dismiss(prompt));
    }
    static void NewSession(){
        session++;
        // A retiring approval may synchronously open a replacement. Clear only the old one.
        if(decision is {Leaving:true})decision=null;
        else InvalidateApproval();
    }
    static void FinishDecision(Decision op){if(decision==op)decision=null;op.Stop.Dispose();}
    internal static void CheckSeed(string seed,string? actual){
        if(string.IsNullOrWhiteSpace(seed)||seed!=actual)throw new IOException("种子校验失败，已取消建房。");
    }
    internal sealed record ExitMarker(long Session,string Path,string Id,Task? Pending=null);
    internal static void ExitStart(out ExitMarker? __state){
        __state=watched!=null&&marker!=null&&markedId!=null?new(session,marker,markedId,MegaCrit.Sts2.Core.Saves.SaveManager.Instance.CurrentRunSaveTask):null;
    }
    internal static void ExitResult(ExitMarker? __state,ref Task __result){
        if(__state!=null)__result=CompleteExit(__result,__state);
    }
    static async Task CompleteExit(Task task,ExitMarker state){
        await task;
        if(state.Pending!=null)await state.Pending;
        if(session==state.Session&&!Active&&Marker(Catalog)==state.Path)RemoveMarker(state);
    }
    static void RemoveMarker(ExitMarker state)=>Guard(()=>{
        if(state.Session==session&&File.Exists(state.Path)&&File.ReadAllText(Plain(state.Path))==state.Id)File.Delete(state.Path);
    });
    static bool TimedOut(long start,long now)=>now-start>=15000;
    // One prompt and one verified revision on both platforms.
    internal static Task RequestReload()=>Decide(false);
    internal static Task RequestRestart(bool random)=>Decide(true,random?Restart.Random:Restart.Same);
    internal static void CancelPreview(){if(decision is {Leaving:false} && !QuickReload.Busy)InvalidateApproval();}
    static string? marker,markedId;
    static string Marker(RunCatalog c)=>Path.Combine(c.RootPath,"crew-session.txt");
    static void MarkSession(){
        if(watched==null||!Active||!RunManager.Instance.IsInProgress)return;
        var e=Prop<RunEntry?>("SaveLibrary","ActiveEntry");
        if(e==null||markedId==e.Id||e.Owner!=Settings.PlayerId)return;
        var path=Marker(Catalog);var temp=path+"."+Guid.NewGuid().ToString("N");
        try{File.WriteAllText(temp,e.Id);File.Move(temp,path,true);}finally{File.Delete(temp);}
        marker=path;markedId=e.Id;
    }
    static void ClearSession(){
        marker=null;markedId=null;InvalidateApproval();
    }
    internal static string Room(byte[] data){
        try {
            using var doc=JsonDocument.Parse(data.AsMemory(data.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble)?3:0));
            var acts=doc.RootElement.GetProperty("map_point_history");var points=acts[acts.GetArrayLength()-1];
            var rooms=points[points.GetArrayLength()-1].GetProperty("rooms");
            return rooms[rooms.GetArrayLength()-1].GetProperty("room_type").GetString() switch {
                "monster"=>"普通战斗","elite"=>"精英战斗","boss"=>"首领战斗","event"=>"事件","shop"=>"商店","rest_site"=>"休息处","treasure"=>"宝箱",_=>"房间未知"};
        }catch(Exception){return "房间未知";}
    }
    static Task<string> PreviewAsync(VerifiedSave point,CancellationToken stop)=>point.CachedRoom is {} room
        ? Task.FromResult(DescribePoint(point.Entry,point.Bytes,room)) : Task.Run(()=>DescribePoint(point.Entry,point.Bytes),stop);
    static string Preview(RunCatalog c,RunEntry e)=>DescribePoint(e,c.ReadPayload(e));
    static string DescribePoint(RunEntry e,byte[] data,string? room=null)=>$"第 {e.Act} 幕 · 第 {e.Floor} 层 · {room??Room(data)}\n{e.PlayerCount} 人 · {e.SavedAt.ToLocalTime():MM-dd HH:mm:ss}";
    static Task<bool> Ask(Node owner,string title,string text,string button,string key="CrewPrompt")=>(Task<bool>)Call("NativeUi","Confirm",owner,title,text,button,key)!;
    enum Restart { None, Same, Random, Recover }
    static string SavedSeed(byte[] bytes){
        var run=(MegaCrit.Sts2.Core.Saves.SerializableRun)Call("SaveLibrary","Decode",bytes,false)!;
        return RequireSeed(run.SerializableRng.Seed);
    }
    static string RequireSeed(string? seed){
        if(string.IsNullOrWhiteSpace(seed))throw new IOException("存档没有种子，无法同种重开。");
        return seed;
    }
    static void RequireCurrent(RunCatalog c,RunEntry entry){
        var current=c.Read(entry.Id);
        if(current.Owner!=Settings.PlayerId||entry.Owner!=current.Owner||current.Revision!=entry.Revision||
            current.PayloadHash!=entry.PayloadHash||current.SourceKey!=entry.SourceKey)throw new IOException("存档或房主已变化，请刷新后再试。");
    }
    static async Task Decide(bool exit,Restart restart=Restart.None,PeerRequest? peer=null){
        if(dialog||SaveExitGuard.Busy||RoomDeparture.Notifying||watched==null||!Active)return;
        bool recovering=restart==Restart.Recover;
        var lost=recovering?interruption:null;
        if(recovering && !StillMissing(lost))return;
        // A manual decision (even if canceled) supersedes a still-pending disconnect callback.
        pendingPrompt=null;
        if(recovering)restart=Restart.None;
        var op=decision=new Decision();var host=watched;
        var room=AdmissionTransport.Session;
        var policy=options;
        var direct=!exit&&!policy.ConfirmEvery&&(peer==null || policy.AllowPeerReload && !peer.Diverged);
        var checkPeer=peer?.Bind();
        try {
            var game=NGame.Instance!;
            bool Valid()=>decision==op&&(!recovering||StillMissing(lost))&&Active&&ReferenceEquals(host,watched)&&RunManager.Instance.IsInProgress&&!RunManager.Instance.IsCleaningUp&&!game.Transition.InTransition&&!Prop<bool>("QuickReload","Busy")&&!Prop<bool>("RunEndFlow","Pending");
            if(!Valid()){Report("当前正在切换或结算，请稍后再试");return;}
            checkPeer?.Invoke();
            var point=await (Task<VerifiedSave>)Call("SaveLibrary","EnsureSaved",false,op.Stop.Token)!;
            if(!Valid() || decision!=op || room!=AdmissionTransport.Session)return;
            var c=point.Catalog;var e=point.Entry;
            var trusted=Prop<bool>("RunStateTrust","Trusted");
            // Ordinary confirmation does not authorize an unreported divergence.
            // Only consent to the explicit local/peer desync warning can do that.
            var diverged=!trusted || peer?.Diverged==true;
            var bytes=point.Bytes;
            var preview=restart==Restart.None && (exit || !trusted || !direct) ? await PreviewAsync(point,op.Stop.Token) : "";
            if(!Valid() || decision!=op || room!=AdmissionTransport.Session)return;
            var text=preview+(trusted?"":"\n已失步，仅使用上次可信存档。")+(exit?"\n所有人将离开本局。房主建立续玩大厅后，队友需手动重新加入。":"\n全员将回到这个保存点，之后的操作会撤销。读档失败时可能需要重新组队。");
            RestartPreferences? preferences=null;
            var title=exit?"保存并重建房间？":"全员快速 SL？";
            if(peer!=null){checkPeer?.Invoke();text=$"{peer.Name} 申请快速 SL。"+(peer.Diverged?"队友报告失步，请核对保存点。":"")+"\n"+text;}
            if(recovering){
                if(!trusted||!CanRecover(e,bytes))return;
                title="队友掉线，回到保存点？";
                text=preview+"\n之后的操作将撤销。房主将开续玩大厅，队友请用原地址手动加入并确认空闲角色。取消后保留备份，可手动重建。";
            }
            if(restart!=Restart.None){
                if(!trusted)throw new IOException("已失步，请先恢复可信保存点。");
                var run=ValidateSnapshot(e,bytes);
                var seed=restart==Restart.Same?RequireSeed(run.SerializableRng.Seed):null;
                preferences=RestartPreferences.Capture(e,run,Settings,seed);
                title=seed==null?"随机重开？":"同种重开？";
                text=(seed==null?"新随机种子":"种子："+seed)+"\n"+preferences.Preview+"\n保留原档，新建选角大厅。队友须重新加入、选角并就绪。";
            }
            if(lost?.Automatic==true){
                if(!await CountDown(game,text,()=>Valid() && autoRebuild && RunStateTrust.Trusted &&
                    SaveLibrary.ActiveEntry?.Revision==e.Revision && !RunManager.Instance.HasRunEnded &&
                    !RunManager.Instance.IsAbandoned && !RunManager.Instance.IsGameOver)){
                    if(decision==op && StillMissing(lost))Report("已取消自动重建，可手动保存并重建");
                    return;
                }
            }else if(exit||!trusted||!direct){
                op.Prompt="CrewDecision"+Guid.NewGuid().ToString("N");
                if(!await Ask(game,title,text,exit?"退出并重建":"读档",op.Prompt)){
                    if(peer!=null && decision==op && room==AdmissionTransport.Session){checkPeer?.Invoke();peer.Decline();}
                    return;
                }
                op.Prompt=null;
            }
            if(decision!=op || room!=AdmissionTransport.Session)return;
            if(!Valid()||Catalog.RootPath!=c.RootPath||trusted!=Prop<bool>("RunStateTrust","Trusted")||Prop<RunEntry?>("SaveLibrary","ActiveEntry")?.Revision!=e.Revision||MegaCrit.Sts2.Core.Saves.SaveManager.Instance.CurrentRunSaveTask is {IsCompleted:false}) {Report("对局已变化，请重新操作");return;}
            RequireCurrent(c,e);
            if(!exit){
                checkPeer?.Invoke();
                await (Task)Call("QuickReload","StartApproved","",point,checkPeer,diverged)!;
                return;
            }
            preferences?.RequireSettings(Settings);
            if(recovering){
                SaveLibrary.CheckPoint(point,op.Stop.Token);
                if(!CanRecover(e,bytes))return;
            }
            Backup(c,e,restart==Restart.None?"重建":"重开");
            if(recovering){
                await game.ToSignal(game.GetTree(),SceneTree.SignalName.ProcessFrame);
                if(!Valid()||!RunStateTrust.Trusted||!CanRecover(e,bytes))return;
                SaveLibrary.CheckPoint(point,op.Stop.Token);
                RequireCurrent(c,e);
            }
            using var departure=await RoomDeparture.Notify(host,restart!=Restart.None,op.Stop.Token);
            if(!Valid() || !departure.Delivered || room!=AdmissionTransport.Session || trusted!=Prop<bool>("RunStateTrust","Trusted") ||
                Catalog.RootPath!=c.RootPath || Prop<RunEntry?>("SaveLibrary","ActiveEntry")?.Revision!=e.Revision || !StillSafeToExit())return;
            RequireCurrent(c,e);preferences?.RequireSettings(Settings);
            op.Leaving=true;
            var previous=new ExitMarker(session,Marker(c),e.Id);
            var start=System.Environment.TickCount64;
            try{await game.ReturnToMainMenu().WaitAsync(TimeSpan.FromSeconds(15));}
            catch(TimeoutException){throw new IOException("返回大厅超时，已保留备份。请手动重建。");}
            if(decision!=op)return;
            while(Active||game.MainMenu==null||game.Transition.InTransition){
                if(TimedOut(start,System.Environment.TickCount64))throw new IOException("返回大厅超时，已保留备份。请手动重建。");
                await game.ToSignal(game.GetTree(),SceneTree.SignalName.ProcessFrame);
                if(decision!=op)return;
            }
            Call("RunStorage","RequireIdle");
            if(game.MainMenu==null||game.Transition.InTransition||Catalog.RootPath!=c.RootPath)throw new IOException("请从多人菜单重建上局。");
            var stack=game.MainMenu.SubmenuStack;var menu=stack.GetSubmenuType<NMultiplayerSubmenu>();stack.Push(menu);
            await game.ToSignal(game.GetTree(),SceneTree.SignalName.ProcessFrame);
            if(decision!=op||Active)return;
            if(!GodotObject.IsInstanceValid(menu)||!menu.IsVisibleInTree()||Catalog.RootPath!=c.RootPath)throw new IOException("请从多人菜单重建上局。");
            Call("RunStorage","RequireIdle");RequireCurrent(c,e);
            await LanSession.Open(menu,null,preferences==null?e:null,preferences,nextRoom:departure.NextRoom);
            FinishRebuild(previous,restart);
        }catch(Exception ex){if(decision==op||op.Leaving)Guard(()=>Notice(NGame.Instance!,ex.GetBaseException().Message));}finally{FinishDecision(op);}
    }
    static bool StillSafeToExit()=>!SaveLibrary.Writing && MegaCrit.Sts2.Core.Saves.SaveManager.Instance.CurrentRunSaveTask is not {IsCompleted:false} &&
        !RunManager.Instance.HasRunEnded && !RunManager.Instance.IsAbandoned && !RunManager.Instance.IsGameOver;
    static bool CanRecover(RunEntry e,byte[] bytes){
        var manager=RunManager.Instance;
        if(manager.HasRunEnded || manager.IsAbandoned || manager.IsGameOver || !ReferenceEquals(manager.NetService,watched) ||
           SaveLibrary.ActiveEntry?.Revision!=e.Revision || MegaCrit.Sts2.Core.Saves.SaveManager.Instance.CurrentRunSaveTask is {IsCompleted:false})return false;
        RunStorage.ValidateEnvironment(e);
        var run=ValidateSnapshot(e,bytes);
        if(run.WinTime!=0 || run.Players.All(p=>p.CurrentHp<=0) || Archived(Catalog,e))return false;
        var state=manager.DebugOnlyGetState();
        return state!=null && e.Owner==Settings.PlayerId &&
            SavedLobby.Roster(state.Players.Select(p=>p.NetId)).SequenceEqual(e.Slots.Select(s=>s.NativeId).Order());
    }
    static void FinishRebuild(ExitMarker previous,Restart restart){
        // Same-run rebuild: keep the checkpoint recoverable even if the lobby crashes before the next HUD tick.
        if(restart!=Restart.None&&session==previous.Session+1&&watched!=null&&Active&&Marker(Catalog)==previous.Path)
            RemoveMarker(previous with {Session=session});
    }
    static RunEntry? RecoveryTarget(RunCatalog c,ExitMarker previous){
        if(previous.Session!=session||Active||dialog||c.RootPath!=Catalog.RootPath||Marker(c)!=previous.Path||
           !File.Exists(previous.Path)||File.ReadAllText(Plain(previous.Path))!=previous.Id||c.IsRetired(previous.Id,""))return null;
        var current=c.Read(previous.Id);
        return current.Owner==Settings.PlayerId&&!Archived(c,current)?current:null;
    }
    static async Task Interrupted(Control menu){
        var generation=session;
        try {
            var c=Catalog;var path=Marker(c);
            await menu.ToSignal(menu.GetTree(),SceneTree.SignalName.ProcessFrame);
            if(session!=generation||Active||dialog||!GodotObject.IsInstanceValid(menu)||!menu.IsVisibleInTree()||
               menu.IsQueuedForDeletion()||Catalog.RootPath!=c.RootPath||!File.Exists(path))return;
            var id=File.ReadAllText(Plain(path));if(!Guid.TryParseExact(id,"N",out _))return;
            var previous=new ExitMarker(session,path,id);
            if(c.IsRetired(id,"")){RemoveMarker(previous);return;}
            var e=await ScanAsync(()=>c.Read(id),CancellationToken.None);
            if(e.Owner!=Settings.PlayerId||Catalog.RootPath!=c.RootPath)return;
            if(session!=previous.Session||!GodotObject.IsInstanceValid(menu)||!menu.IsVisibleInTree()||Active||dialog)return;
            var pending=MegaCrit.Sts2.Core.Saves.SaveManager.Instance.CurrentRunSaveTask;
            if(pending!=null)try{await pending;}catch(Exception){ /* Last committed checkpoint remains recoverable. */ }
            if(await WaitForEnding(c,e,previous.Session))return;
            bool Current()=>GodotObject.IsInstanceValid(menu)&&menu.IsVisibleInTree()&&!menu.IsQueuedForDeletion()&&
                !menu.HasNode("CrewHistory")&&!menu.HasNode("RunSaveBrowser");
            if(!Current()||RecoveryTarget(c,previous) is not {} target||target.SourceKey!=e.SourceKey)return;
            var yes=await Ask(menu,"上次联机尚无结束确认",Preview(c,target)+"\n取消会保留恢复入口。已完结可在存档管理中「标记已结束」。","恢复房间");
            if(!yes||!Current()||RecoveryTarget(c,previous) is not {} confirmed||confirmed.Revision!=target.Revision)return;
            RequireCurrent(c,target);
            Call("RunStorage","RequireIdle");await (Task)Call("LanSession","Host",menu,null,target)!;
        }catch(OperationCanceledException){}catch(Exception ex){
            if(session==generation&&!Active&&GodotObject.IsInstanceValid(menu)&&menu.IsVisibleInTree())
                Guard(()=>Notice(menu,"恢复失败，请查看存档管理："+ex.GetBaseException().Message));
        }
    }
}