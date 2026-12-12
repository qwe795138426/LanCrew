using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Core;
using System.Text.Json;
namespace LanCrew;
public static partial class Plugin {
    static bool disconnected,dialog;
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
        if(file!=null)Guard(()=>File.Delete(file));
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
    static string Preview(RunCatalog c,RunEntry e)=>$"第 {e.Act} 幕 · 第 {e.Floor} 层 · {Room(c.ReadPayload(e))}\n{e.PlayerCount} 人 · {e.SavedAt.ToLocalTime():MM-dd HH:mm:ss}";
    static Task<bool> Ask(Node owner,string title,string text,string button)=>(Task<bool>)Call("NativeUi","Confirm",owner,title,text,button,"CrewPrompt")!;
    static bool approved;
    static bool BeforeReload(string __0,ref Task __result){
        if(approved||!string.IsNullOrEmpty(__0)||watched==null)return true;
        __result=dialog?Task.CompletedTask:Decide(false);return false;
    }
    static async Task Decide(bool exit){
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
            var text=Preview(c,e)+(trusted?"":"\n已失步，仅使用上次可信存档。")+(exit?"\n所有人将离开本局，房主重新开房。":"\n全员将回到这个保存点。");
            if(!await Ask(game,exit?"保存并重建房间？":"全员快速 SL？",text,exit?"退出并重建":"读档"))return;
            if(!Valid()||trusted!=Prop<bool>("RunStateTrust","Trusted")||Prop<RunEntry?>("SaveLibrary","ActiveEntry")?.Revision!=e.Revision||MegaCrit.Sts2.Core.Saves.SaveManager.Instance.CurrentRunSaveTask is {IsCompleted:false}) {Report("对局已变化，请重新确认");return;}
            if(!exit){
                Task task;approved=true;
                try{task=(Task)Call("QuickReload","StartHost","")!;}finally{approved=false;}
                await task;return;
            }
            Backup(c,e,"重建");
            await game.ReturnToMainMenu();
            for(int i=0;i<300 && (Active||game.MainMenu==null||game.Transition.InTransition);i++)await game.ToSignal(game.GetTree(),SceneTree.SignalName.ProcessFrame);
            Call("RunStorage","RequireIdle");
            if(game.MainMenu==null||game.Transition.InTransition||Catalog.RootPath!=c.RootPath)throw new IOException("请从多人菜单重建上局。");
            var stack=game.MainMenu.SubmenuStack;var menu=stack.GetSubmenuType<NMultiplayerSubmenu>();stack.Push(menu);
            await game.ToSignal(game.GetTree(),SceneTree.SignalName.ProcessFrame);
            if(!menu.IsVisibleInTree()||c.Read(e.Id).Revision!=e.Revision)throw new IOException("请从多人菜单重建上局。");
            Call("LanSession","Host",menu,null,e);
        }catch(Exception ex){Guard(()=>Notice(NGame.Instance!,ex.GetBaseException().Message));}finally{dialog=false;}
    }
    static async Task Interrupted(Control menu){
        try {
            var c=Catalog;var path=Marker(c);if(!File.Exists(path))return;
            var id=File.ReadAllText(path);if(!Guid.TryParseExact(id,"N",out _))return;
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