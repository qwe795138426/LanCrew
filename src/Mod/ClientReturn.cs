using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

internal static class ClientReturn
{
    internal static JoinedSeat? LastSeat { get; private set; }
    internal static bool Opening { get; private set; }
    private static ReturnAddress? pending;
    private static Action? dismiss;
    private static CanvasLayer? notice;
    internal static void Remember(JoinedSeat seat)=>LastSeat=seat;
    // Failed manual attempts should not erase the last successfully occupied role. The hint
    // is matched by local identity, profile, endpoint and saved adventure before every use.
    internal static void NewSession(bool keepSeat=false){pending=null;dismiss?.Invoke();if(!keepSeat)LastSeat=null;}

    // Independent of the collapsible HUD and non-interactive, even during a pause menu.
    internal static void ShowNotice(Departure kind)
    {
        HideNotice();
        var tree=NGame.Instance!.GetTree();
        notice=new CanvasLayer{Name="CrewRoomNotice",Layer=120};tree.Root.AddChild(notice);
        var layer=notice;
        var text=NativeUi.Label(notice,kind==Departure.Restart ? "房主即将重开。请返回大厅，手动重新加入并选角。" :
            "房主即将重建续玩大厅。请手动重新加入并确认角色。",24,true);
        text.HorizontalAlignment=HorizontalAlignment.Center;text.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopWide);
        text.OffsetTop=20;text.OffsetBottom=100;text.AddThemeStyleboxOverride("normal",LanCrew.Plugin.Plate("10212af5","b39156"));
        var timer=new Godot.Timer{OneShot=true,WaitTime=30,IgnoreTimeScale=true,ProcessMode=Node.ProcessModeEnum.Always};
        layer.AddChild(timer);timer.Timeout+=()=>{if(ReferenceEquals(layer,notice))HideNotice();};timer.Start();
    }
    internal static void HideNotice(){var old=notice;notice=null;if(old!=null && GodotObject.IsInstanceValid(old))old.QueueFree();}

    internal static void Offer(ReturnAddress address,Func<bool> sameGeneration)
    {
        dismiss?.Invoke();pending=address;
        _=AfterNativeReturn(address,sameGeneration);
    }
    private static async Task AfterNativeReturn(ReturnAddress address,Func<bool> sameGeneration)
    {
        NativePage? prompt=null;
        try {
            var game=NGame.Instance!;var tree=game.GetTree();
            bool Current()=>ReferenceEquals(address,pending) && sameGeneration() && !LanSession.Active && ReferenceEquals(LastSeat,address.Seat) &&
                address.Seat.Local(LanSession.Settings.PlayerId,RunStorage.Scope) && GodotObject.IsInstanceValid(game);
            var oldStack=game.MainMenu?.SubmenuStack;
            var oldTop=oldStack?.SubmenusOpen==true?oldStack.Peek():null;
            NMultiplayerSubmenu? returnedMenu=null;
            // The native disconnect and error dialog own the transition. Waiting here is local UI work only.
            do {
                await tree.ToSignal(tree,SceneTree.SignalName.ProcessFrame);
                if(!Current() || NativeUi.Top!=null)return;
                if(game.MainMenu?.SubmenuStack is {SubmenusOpen:true} open){
                    // Let the original native lobby unwind. Never follow a user into another submenu.
                    if(oldTop==null || !ReferenceEquals(open,oldStack))return;
                    if(open.Peek() is NMultiplayerSubmenu menu)returnedMenu=menu;
                    else if(ReferenceEquals(open.Peek(),oldTop))continue;
                    else return;
                } else returnedMenu=null;
            } while(game.MainMenu==null || game.Transition.InTransition || RunManager.Instance.IsInProgress || NModalContainer.Instance?.OpenModal!=null ||
                game.MainMenu.SubmenuStack.SubmenusOpen && returnedMenu==null);
            var main=game.MainMenu;var stack=main.SubmenuStack;
            bool SameMenu()=>returnedMenu==null?!stack.SubmenusOpen:stack.SubmenusOpen && stack.Peek()==returnedMenu;
            bool OnMain()=>Current() && game.MainMenu==main && !game.Transition.InTransition && !RunManager.Instance.IsInProgress && NModalContainer.Instance?.OpenModal==null;
            var answer=new TaskCompletionSource<bool>();
            void Cancel()=>answer.TrySetResult(false);
            prompt=new NativePage{Name="CrewReturnOffer",Heading="返回原房间？",Dialog=true};
            ((Node?)returnedMenu??main).AddChild(prompt);NativeUi.Label(prompt.Body,address.Message+"\n不会自动查房或连接；取消后也可从加入页手动连接。",25);
            prompt.CloseRequested=Cancel;prompt.TreeExiting+=Cancel;stack.StackModified+=Cancel;dismiss=Cancel;
            bool yes;
            try {
                var back=new UiAction(prompt.Footer,"取消",Cancel);
                new UiAction(prompt.Footer,"返回原房间",()=>answer.TrySetResult(OnMain() && SameMenu()));
                NativeUi.FocusPage(prompt,back.Node);yes=await answer.Task;
            } finally {
                if(dismiss==Cancel)dismiss=null;
                if(GodotObject.IsInstanceValid(stack))stack.StackModified-=Cancel;
                if(GodotObject.IsInstanceValid(prompt)){prompt.TreeExiting-=Cancel;prompt.QueueFree();}
            }
            if(!yes || !OnMain() || !SameMenu() || NativeUi.Top!=null)return;
            try { RunStorage.RequireIdle(); }
            catch(InvalidOperationException ex){NativeUi.Notice((Node?)returnedMenu??main,"暂时无法返回原房间",ex.Message+" 稍后可从加入页手动连接。");return;}
            Opening=true;
            try {
                var menu=returnedMenu??stack.GetSubmenuType<NMultiplayerSubmenu>();if(returnedMenu==null)stack.Push(menu);
                await tree.ToSignal(tree,SceneTree.SignalName.ProcessFrame);
                if(OnMain() && stack.Peek()==menu && menu.IsVisibleInTree() && !menu.IsQueuedForDeletion())
                    LanPanel.Open(menu,LanPage.Join,address);
            } finally { Opening=false; }
        } catch(Exception ex){GD.PushWarning("[LanCrew] 返回原房间入口已关闭："+ex.GetType().Name);}
        finally {if(ReferenceEquals(address,pending))pending=null;if(prompt!=null && GodotObject.IsInstanceValid(prompt) && !prompt.IsQueuedForDeletion())prompt.QueueFree();}
    }
}
