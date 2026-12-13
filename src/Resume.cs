using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Core;
using System.Text.Json;
namespace LanCrew;
public static partial class Plugin {
    static bool disconnected,dialog,normalExit;
    static string? expectedSeed;
    static bool seedApplied;
    static void SeedLobby(MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectScreen __instance){
        if(expectedSeed is not {} seed||!Active)return;
        var lobby=__instance.Lobby;
        lobby.SetSeed(seed);
        CheckSeed(seed,lobby.Seed);
        seedApplied=true;
    }
    static void CheckSeed(string seed,string? actual){
        if(string.IsNullOrWhiteSpace(seed)||seed!=actual)throw new IOException("种子校验失败，已取消建房。");
    }
    static void NormalExit(){if(watched!=null)normalExit=true;}
    static bool TimedOut(long start,long now)=>now-start>=15000;
    static (object host,string revision)? linuxPreview;
    static void FirstPrompt(ref string __2,string __4,out (object host,string revision)? __state){
        __state=null;
        if(__4!="LinuxHostSlConfirm"||watched==null||dialog)return;
        try {
            var e=Prop<RunEntry?>("SaveLibrary","ActiveEntry");
            if(e==null||!Prop<bool>("RunStateTrust","Trusted"))return;
            __2=Preview(Catalog,e)+"\n"+__2;
            __state=(watched,e.Revision);
        }catch(Exception ex){Console.Error.WriteLine(ex.Message);}
    }
    static void FirstAnswer((object host,string revision)? __state,ref Task<bool> __result){
        if(__state is {} state)__result=Remember(__result,state);
        static async Task<bool> Remember(Task<bool> task,(object host,string revision) state){
            var accepted=await task;
            if(accepted&&ReferenceEquals(watched,state.host))linuxPreview=state;
            return accepted;
        }
    }
    static string? marker,markedId;
    static string Marker(RunCatalog c)=>Path.Combine(c.RootPath,"crew-session.txt");
    static void MarkSession(){
        if(watched==null||!Active||!RunManager.Instance.IsInProgress)return;
        var e=Prop<RunEntry?>("SaveLibrary","ActiveEntry");
        if(e==null||markedId==e.Id||e.Owner!=Settings.PlayerId)return;
        var path=Marker(Catalog);File.WriteAllText(path+".tmp",e.Id);File.Move(path+".tmp",path,true);
        marker=path;markedId=e.Id;
    }
    static void ClearSession(){
        var file=marker;marker=null;markedId=null;
        if(file!=null&&normalExit)Guard(()=>File.Delete(file));
        normalExit=false;linuxPreview=null;
    }
    static string Room(byte[] data){
        try {
            using var doc=JsonDocument.Parse(data);
            var acts=doc.RootElement.GetProperty("map_point_history");var points=acts[acts.GetArrayLength()-1];
            var rooms=points[points.GetArrayLength()-1].GetProperty("rooms");
            return rooms[rooms.GetArrayLength()-1].GetProperty("room_type").GetString() switch {
                "monster"=>"普通战斗","elite"=>"精英战斗","boss"=>"首领战斗","event"=>"事件","shop"=>"商店","rest_site"=>"休息处","treasure"=>"宝箱",_=>"房间未知"};
        }catch(Exception){return "房间未知";}
    }
    static string Preview(RunCatalog c,RunEntry e)=>DescribePoint(e,c.ReadPayload(e));
    static string DescribePoint(RunEntry e,byte[] data)=>$"第 {e.Act} 幕 · 第 {e.Floor} 层 · {Room(data)}\n{e.PlayerCount} 人 · {e.SavedAt.ToLocalTime():MM-dd HH:mm:ss}";
    static Task<bool> Ask(Node owner,string title,string text,string button)=>(Task<bool>)Call("NativeUi","Confirm",owner,title,text,button,"CrewPrompt")!;
    enum Restart { None, Same, Random }
    static object? quickHost;
    static string SavedSeed(byte[] bytes){
        var run=(MegaCrit.Sts2.Core.Saves.SerializableRun)Call("SaveLibrary","Decode",bytes,false)!;
        return RequireSeed(run.SerializableRng.Seed);
    }
    static string RequireSeed(string? seed){
        if(string.IsNullOrWhiteSpace(seed))throw new IOException("存档没有种子，无法同种重开。");
        return seed;
    }
    static bool approved;
    static bool BeforeReload(string __0,ref Task __result){
        if(approved||!string.IsNullOrEmpty(__0)||watched==null)return true;
        if(!dialog && !options.ConfirmEvery && ReferenceEquals(quickHost,watched) && Prop<bool>("RunStateTrust","Trusted"))return true;
        __result=dialog?Task.CompletedTask:Decide(false);return false;
    }
    static async Task Decide(bool exit,Restart restart=Restart.None){
        if(dialog||watched==null||!Active)return;
        dialog=true;var host=watched;
        try {
            var game=NGame.Instance!;
            bool Valid()=>Active&&ReferenceEquals(host,watched)&&RunManager.Instance.IsInProgress&&!RunManager.Instance.IsCleaningUp&&!game.Transition.InTransition&&!Prop<bool>("QuickReload","Busy")&&!Prop<bool>("RunEndFlow","Pending");
            if(!Valid()){Report("当前正在切换或结算，请稍后再试");return;}
            await (Task)Call("SaveLibrary","EnsureSaved",false)!;
            if(!Valid())return;
            var c=Catalog;var e=Prop<RunEntry>("SaveLibrary","ActiveEntry");
            var trusted=Prop<bool>("RunStateTrust","Trusted");
            var bytes=c.ReadPayload(e);
            var text=(restart==Restart.None?DescribePoint(e,bytes):"")+(trusted?"":"\n已失步，仅使用上次可信存档。")+(exit?"\n所有人将离开本局，房主重新开房。":"\n全员将回到这个保存点。");
            string? seed=null;
            var title=exit?"保存并重建房间？":"全员快速 SL？";
            if(restart!=Restart.None){
                if(!trusted)throw new IOException("已失步，请先恢复可信保存点。");
                var run=ValidateSnapshot(e,bytes);
                if(restart==Restart.Same)seed=RequireSeed(run.SerializableRng.Seed);
                title=seed==null?"随机重开？":"同种重开？";
                text=(seed==null?"新随机种子":"种子："+seed)+"\n保留原档，新建选角大厅。队友需要重新加入。";
            }else if(!exit&&!options.ConfirmEvery)text+="\n本房间后续快速 SL 将直接读档。";
            var first=linuxPreview;linuxPreview=null;
            if(exit||!trusted||first==null||!ReferenceEquals(first.Value.host,host)||first.Value.revision!=e.Revision)
                if(!await Ask(game,title,text,exit?"退出并重建":"读档"))return;
            if(!Valid()||trusted!=Prop<bool>("RunStateTrust","Trusted")||Prop<RunEntry?>("SaveLibrary","ActiveEntry")?.Revision!=e.Revision||MegaCrit.Sts2.Core.Saves.SaveManager.Instance.CurrentRunSaveTask is {IsCompleted:false}) {Report("对局已变化，请重新确认");return;}
            if(!exit){
                var completed=Prop<int>("QuickReload","Completed");
                Task task;approved=true;
                try{task=(Task)Call("QuickReload","StartHost","")!;}finally{approved=false;}
                await task;
                if(ReferenceEquals(host,watched)&&Prop<int>("QuickReload","Completed")>completed)quickHost=host;
                return;
            }
            Backup(c,e,restart==Restart.None?"重建":"重开");
            normalExit=true;
            try{await game.ReturnToMainMenu();}catch{normalExit=false;throw;}
            var start=System.Environment.TickCount64;
            while(Active||game.MainMenu==null||game.Transition.InTransition){
                if(TimedOut(start,System.Environment.TickCount64))throw new IOException("返回大厅超时，已保留备份。请手动重建。");
                await game.ToSignal(game.GetTree(),SceneTree.SignalName.ProcessFrame);
            }
            Call("RunStorage","RequireIdle");
            if(game.MainMenu==null||game.Transition.InTransition||Catalog.RootPath!=c.RootPath)throw new IOException("请从多人菜单重建上局。");
            var stack=game.MainMenu.SubmenuStack;var menu=stack.GetSubmenuType<NMultiplayerSubmenu>();stack.Push(menu);
            await game.ToSignal(game.GetTree(),SceneTree.SignalName.ProcessFrame);
            if(!menu.IsVisibleInTree()||c.Read(e.Id).Revision!=e.Revision)throw new IOException("请从多人菜单重建上局。");
            if(restart==Restart.None)Call("LanSession","Host",menu,null,e);
            else {
                expectedSeed=seed;seedApplied=false;
                try {
                    Call("LanSession","Host",menu,(seed==null?"随机重开":"同种重开")+DateTime.Now.ToString(" MM-dd HH:mm"),null);
                    if(seed!=null&&!seedApplied){
                        watched?.Disconnect(MegaCrit.Sts2.Core.Entities.Multiplayer.NetError.InternalError,true);
                        throw new IOException("未能设置种子，请重新建房。");
                    }
                    if(seed!=null)Report("同种重开 · "+seed);
                } finally {expectedSeed=null;}
            }
        }catch(Exception ex){Guard(()=>Notice(NGame.Instance!,ex.GetBaseException().Message));}finally{dialog=false;}
    }
    static async Task Interrupted(Control menu){
        try {
            var c=Catalog;var path=Marker(c);if(!File.Exists(path))return;
            var id=File.ReadAllText(path);if(!Guid.TryParseExact(id,"N",out _))return;
            if(c.IsRetired(id,"")){File.Delete(path);return;}
            var e=c.Read(id);if(e.Owner!=Settings.PlayerId)return;
            await menu.ToSignal(menu.GetTree(),SceneTree.SignalName.ProcessFrame);
            if(!GodotObject.IsInstanceValid(menu)||!menu.IsVisibleInTree()||Active||dialog)return;
            var yes=await Ask(menu,"上次联机未正常结束",Preview(c,e),"恢复房间");
            if(Active||!GodotObject.IsInstanceValid(menu)||!menu.IsVisibleInTree()||Catalog.RootPath!=c.RootPath)return;
            if(!yes){File.Delete(path);return;}
            Call("RunStorage","RequireIdle");Call("LanSession","Host",menu,null,e);
        }catch(Exception ex){Guard(()=>Notice(menu,"恢复失败，请查看存档管理："+ex.GetBaseException().Message));}
    }
}