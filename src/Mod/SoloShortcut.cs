using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Only coordinates native operations. No scene/input lock, save hook or archive.
internal sealed class SoloTransition
{
    internal bool Busy {get;private set;}
    private Task? pending;
    private WeakReference<object>? owner;
    internal async Task Run(object source, Func<Task> leave, Func<Task> resume, TimeSpan timeout, Action<string> report, Func<Task>? settle=null, Func<Task<bool>>? confirm=null)
    {
        if(Busy || (owner!=null && owner.TryGetTarget(out var previous) && ReferenceEquals(previous,source) && pending is {IsCompleted:false}))return;
        Busy=true;
        owner=new(source);
        try {
            if(confirm!=null && !await confirm())return;
            await Watch(leave(),timeout);
            // Native return can complete during menu fade-in. Only the coordinator
            // may invoke resume: a late frame after timeout cannot start a load.
            if(settle!=null)await Watch(settle(),TimeSpan.FromSeconds(Math.Min(8,timeout.TotalSeconds)));
            await Watch(resume(),timeout);
        } catch(TimeoutException){report("单人 SL 等待超时。请等原版切换完成，必要时从主菜单继续。");}
        catch(Exception){report("单人 SL 已停止。请核对当前存档，必要时从主菜单继续。");}
        finally {Busy=false;if(pending is not {IsCompleted:false}){owner=null;pending=null;}}
    }
    private async Task Watch(Task task,TimeSpan timeout)
    {
        pending=task;
        // A timed-out native operation can finish later. Observe faults only; never chain another load.
        _=task.ContinueWith(t=>{_ = t.Exception;},TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        await task.WaitAsync(timeout);
    }
}

internal static class SoloShortcut
{
    private static readonly SoloTransition Flow=new();
    private static bool Clear(NGame game,bool allowFade=false)=>!LanSession.Active && !QuickReload.Busy && !LanCrew.Plugin.Deciding &&
        NativeUi.Top==null && NModalContainer.Instance?.OpenModal==null && !ReloadUi.IsTyping() &&
        (allowFade || !game.Transition.InTransition) && game.GetWindow().HasFocus();
    internal static bool Matches(ReloadShortcut? binding,int function,bool ctrl,bool alt,bool shift,bool echo)=>
        !echo && binding!=null && binding.FunctionKey==function && binding.Ctrl==ctrl && binding.Alt==alt && binding.Shift==shift;
    internal static SoloAction Select((string Reload,string Same,string Random) keys,int function,bool ctrl,bool alt,bool shift,bool echo)
    {
        bool Hit(string key)=>Matches(ReloadShortcut.Parse(key),function,ctrl,alt,shift,echo);
        return Hit(keys.Reload)?SoloAction.Reload:Hit(keys.Same)?SoloAction.Same:Hit(keys.Random)?SoloAction.Random:SoloAction.None;
    }
    internal static bool Handle(NGame game,InputEventKey key)
    {
        void Warn(string message){if(GodotObject.IsInstanceValid(game))LanCrew.Plugin.Toast(game,message);}
        try {
            if(!key.Pressed || key.Echo || key.MetaPressed || Flow.Busy || LanSession.Active)return false;
            var code=key.PhysicalKeycode==Key.None?key.Keycode:key.PhysicalKeycode;
            if(code<Key.F1 || code>Key.F12)return false;
            var manager=RunManager.Instance;
            if(!RunStorage.Solo || !manager.IsInProgress || manager.IsCleaningUp || manager.IsChangingRooms ||
                manager.HasRunEnded || manager.IsAbandoned || manager.IsPaused || !manager.ShouldSave || game.MainMenu!=null)return false;
            var function=(int)(code-Key.F1)+1;
            var action=Select(LanSession.SoloKeys,function,key.CtrlPressed,key.AltPressed,key.ShiftPressed,key.Echo);
            if(action==SoloAction.None || !Clear(game) || NOverlayStack.Instance?.Peek()!=null ||
                ReloadUi.NativeConflict(new ReloadShortcut(function,key.CtrlPressed,key.AltPressed,key.ShiftPressed)))return false;
            var state=manager.DebugOnlyGetState();
            if(state?.CurrentRoom==null || ReloadOpening.Read().Kind is not (OpeningKind.Play or OpeningKind.Outside)){
                Warn("请等当前动作或选择结束后再试。");return false;
            }
            var saves=SaveManager.Instance;
            var profile=saves.CurrentProfileId;
            var method=action==SoloAction.Reload?AccessTools.Method(typeof(NMainMenu),"OnContinueButtonPressedAsync",Type.EmptyTypes):null;
            SerializableRun Read(){
                if(!ReferenceEquals(SaveManager.Instance,saves) || saves.CurrentProfileId!=profile || !saves.HasRunSave ||
                    saves.CurrentRunSaveTask is {IsCompletedSuccessfully:false})throw new InvalidOperationException();
                var read=saves.LoadRunSave();
                return read.Success && read.SaveData is {Players.Count:1} data?data:throw new InvalidDataException();
            }
            var before=Read();
            if((action==SoloAction.Reload && method?.ReturnType!=typeof(Task)) || state.Players.Count!=1 || before.GameMode!=state.GameMode ||
                AccessTools.Field(typeof(RunManager),"_startTime").GetValue(manager) is not long start || start!=before.StartTime ||
                before.SerializableRng.Seed!=state.Rng.StringSeed || before.Players[0].CharacterId?.ToString()!=state.Players[0].Character.Id.ToString() ||
                before.CurrentActIndex!=state.CurrentActIndex || !before.VisitedMapCoords.SequenceEqual(state.VisitedMapCoords) ||
                !RunStorage.Solo || !ReferenceEquals(manager.DebugOnlyGetState(),state) || !Clear(game))throw new InvalidDataException();
            var identity=RunStorage.Key(before);
            NMainMenu? returned=null;
            async Task Settle(){
                returned=game.MainMenu??throw new InvalidOperationException();
                var tree=game.GetTree();var start=Time.GetTicksMsec();
                while(true){
                    if(!ReferenceEquals(NGame.Instance,game) || !GodotObject.IsInstanceValid(game) ||
                       !GodotObject.IsInstanceValid(returned) || !ReferenceEquals(game.MainMenu,returned) ||
                       !returned.IsInsideTree() || returned.IsQueuedForDeletion() || returned.SubmenuStack.SubmenusOpen ||
                       manager.IsInProgress || manager.IsCleaningUp || !Clear(game,true) ||
                       !ReferenceEquals(SaveManager.Instance,saves) || saves.CurrentProfileId!=profile)throw new InvalidOperationException();
                    if(Time.GetTicksMsec()-start>=8000)throw new TimeoutException();
                    if(!game.Transition.InTransition)return;
                    await tree.ToSignal(tree,SceneTree.SignalName.ProcessFrame);
                }
            }
            NativeSoloRestart? restart=null;
            void VerifyMenu(){
                if(!ReferenceEquals(NGame.Instance,game) || manager.IsInProgress || manager.IsCleaningUp || !Clear(game) ||
                    game.MainMenu is not {} menu || !ReferenceEquals(returned,menu) || menu.SubmenuStack.SubmenusOpen)throw new InvalidOperationException();
                var now=Read();
                restart?.Validate(now);
                if(RunStorage.Key(now)!=identity || now.SaveTime!=before.SaveTime || now.CurrentActIndex!=before.CurrentActIndex ||
                   !now.VisitedMapCoords.SequenceEqual(before.VisitedMapCoords) || !ReferenceEquals(game.MainMenu,menu) ||
                   !Clear(game) || manager.IsInProgress || menu.SubmenuStack.SubmenusOpen)throw new InvalidDataException();
            }
            game.GetViewport().SetInputAsHandled();
            if(action==SoloAction.Reload){
                Task Continue(){
                    VerifyMenu();
                    GD.Print("[LanCrew] solo shortcut: native continue");
                    return (Task)method!.Invoke(returned,null)!;
                }
                GD.Print("[LanCrew] solo shortcut: native return");
                _=Flow.Run(state,()=>game.ReturnToMainMenu(),Continue,TimeSpan.FromSeconds(60),Warn,Settle);
                return true;
            }
            restart=new NativeSoloRestart(action,state,before);
            var owner=game.CurrentRunNode??throw new InvalidOperationException();
            var room=state.CurrentRoom;
            Task<bool> Confirm()=>NativeUi.Confirm(owner,action==SoloAction.Same?"同种重开本局？":"随机重开本局？",
                $"沿用角色和进阶 {before.Ascension}，从头开始。当前进度将被替换，先保留本地副本。","确认重开","SoloRestartConfirm");
            bool protectedCopy=false;
            Task Leave(){
                if(!ReferenceEquals(NGame.Instance,game) || !ReferenceEquals(game.CurrentRunNode,owner) ||
                    !ReferenceEquals(manager.DebugOnlyGetState(),state) || !ReferenceEquals(state.CurrentRoom,room) ||
                    !RunStorage.Solo || !manager.IsInProgress || manager.IsPaused || manager.IsChangingRooms || manager.IsCleaningUp ||
                    manager.HasRunEnded || manager.IsAbandoned || !manager.ShouldSave || !Clear(game) || NOverlayStack.Instance?.Peek()!=null ||
                    ReloadOpening.Read().Kind is not (OpeningKind.Play or OpeningKind.Outside))throw new InvalidOperationException();
                var now=Read();restart.Validate(now);
                if(RunStorage.Key(now)!=identity || now.SaveTime!=before.SaveTime || state.AscensionLevel!=before.Ascension ||
                    state.Players.Count!=1 || state.Players[0].Character.Id.ToString()!=before.Players[0].CharacterId?.ToString())throw new InvalidDataException();
                restart.Protect();protectedCopy=true;
                GD.Print("[LanCrew] solo restart: protected native checkpoint");
                return game.ReturnToMainMenu();
            }
            Task Start(){VerifyMenu();return restart.Launch(game,VerifyMenu);}
            _=Flow.Run(state,Leave,Start,TimeSpan.FromSeconds(60),_=>Warn(protectedCopy?
                "重开未确认完成。请等待原版切换，旧档副本已保留在 LanCrew-solo-restart。":"重开已取消，原存档未替换。"),Settle,Confirm);
            return true;
        } catch(NotSupportedException){Warn("快速重开仅支持标准单人冒险。");return true;}
        catch(Exception){Warn("单人快捷操作：未能核对原生保存点或快捷键，请稍后重试。");return false;}
    }
}
