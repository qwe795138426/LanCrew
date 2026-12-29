using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Run cleanup is synchronous; only its own Quit call may keep this exact session alive.
[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.Disconnect))]
internal static class ReloadHostDisconnect
{
    private static bool Prefix(NetHostGameService __instance, NetError reason) =>
        !(QuickReload.SuppressCleanupDisconnect && QuickReload.PreservedService == __instance && reason == NetError.Quit);
}
[HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.Disconnect))]
internal static class ReloadClientDisconnect
{
    private static bool Prefix(NetClientGameService __instance, NetError reason) =>
        !(QuickReload.SuppressCleanupDisconnect && QuickReload.PreservedService == __instance && reason == NetError.Quit);
}

[HarmonyPatch(typeof(ENetPacket), nameof(ENetPacket.FromAppMessage))]
internal static class ReloadGameEpoch
{
    private static void Postfix(ref ENetPacket __result)
    {
        if (!LanSession.Active) return;
        var body=__result.AllBytes.AsSpan(1);
        if (LanCrew.ChatWire.Matches(body) || ReloadWire.Matches(body) || body.StartsWith(AdmissionWire.Magic)) return;
        var packet=GameEpochWire.WrapPacket(__result.AllBytes[0],QuickReload.Epoch,body);
        if(!RitsuNetworkInterop.IsSidecar(body))NativeMessageCompatibility.TranslateOwned(packet.AsSpan(GameEpochWire.PacketHeader),true);
        __result=new ENetPacket(packet);
    }
}

internal static class ReloadRouting
{
    private static long _nextWarning;
    public static bool Route(INetGameService service, ulong sender, ref byte[] packet)
    {
        if (!LanSession.Active) return true;
        if (LanCrew.ChatWire.Matches(packet))
        {
            LanCrew.ChatWire.Receive(service, sender, packet);
            return false;
        }
        if (ReloadWire.Matches(packet))
        {
            try { QuickReload.Receive(service, sender, ReloadWire.Decode(packet)); }
            catch (Exception ex)
            {
                long now=System.Environment.TickCount64;
                if (now>=_nextWarning) { _nextWarning=now+5000; GD.PushWarning("[LanCrew] 拒绝SL控制包：" + ex.GetType().Name); }
            }
            return false;
        }
        if (QuickReload.DropOldTraffic || !GameEpochWire.TryRead(QuickReload.Epoch, packet, out var payload)) return false;
        try {
            if(!RitsuNetworkInterop.IsSidecar(payload))NativeMessageCompatibility.TranslateOwned(payload,false);
            packet=payload;
        }
        catch(InvalidDataException ex){AdmissionTransport.Warn(ex);return false;}
        return true;
    }
}
[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived))]
internal static class ReloadHostRoute
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(NetHostGameService __instance, ulong senderId, ref byte[] packetBytes) => ReloadRouting.Route(__instance, senderId, ref packetBytes);
}
[HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived))]
internal static class ReloadClientRoute
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(NetClientGameService __instance, ulong senderId, ref byte[] packetBytes) => ReloadRouting.Route(__instance, senderId, ref packetBytes);
}

[HarmonyPatch(typeof(Cmd), "WaitInternal")]
internal static class ReloadCancelOldWaits
{
    private static void Postfix(ref Task __result)
    { if (LanSession.Active && !RunStorage.Solo) __result = __result.WaitAsync(QuickReload.GameWaitToken); }
}
[HarmonyPatch(typeof(CombatStateSynchronizer), nameof(CombatStateSynchronizer.WaitForSync))]
internal static class ReloadCancelOldSync
{
    private static void Postfix(ref Task __result)
    { if (LanSession.Active && !RunStorage.Solo) __result = __result.WaitAsync(QuickReload.GameWaitToken); }
}
[HarmonyPatch(typeof(RunManager), nameof(RunManager.Launch))]
internal static class ReloadPreventLateScene
{
    private static void Prefix() { if (!RunStorage.Solo) QuickReload.CheckLoadCancellation(); }
}
[HarmonyPatch(typeof(NCharacterSelectScreen), "StartNewMultiplayerRun")]
internal static class ReloadTrackNewRun
{
    private static void Postfix(Task __result) => QuickReload.TrackStartup(__result);
}
[HarmonyPatch(typeof(NMultiplayerLoadGameScreen), "StartRun")]
internal static class ReloadTrackSavedRun
{
    private static void Postfix(Task __result) => QuickReload.TrackStartup(__result);
}

internal static class ReloadCommand
{
    public static bool Busy => QuickReload.Busy;
    public static string? BlockReason() => QuickReload.BlockReason();
    public static void Request()
    {
        if (LanSession.Active && !RunStorage.Solo) QuickReload.Request();
    }
}

internal static class ReloadUi
{
    private static NativePage? _overlay;
    private static Label? _status;
    private static UiAction? _cancel;
    private static Action? _cancelAction;
    
    private static Window Root => ((SceneTree)Engine.GetMainLoop()).Root;
    public static void Reset() { Hide(); NativeUi.Dismiss("QuickSlNotice"); Array.Clear(_pressed); _shortcutText=null; }
    public static void Progress(string text, Action? cancel)
    {
        NativeUi.Dismiss("QuickSlNotice");
        if (_overlay == null || !GodotObject.IsInstanceValid(_overlay))
        {
            _overlay = new NativePage { Name = "LanQuickReload", Heading = "快速 SL", Dialog = true, Waiting = true };
            Root.AddChild(_overlay); _status = NativeUi.Label(_overlay.Body, text, 24);
            _status.HorizontalAlignment=HorizontalAlignment.Center;
            _cancel = new UiAction(_overlay.Footer, "取消", () => _cancelAction?.Invoke());
            _overlay.CloseRequested = () => _cancelAction?.Invoke();
        }
        _status!.Text = text; _cancelAction = cancel; _cancel!.Node.Visible = cancel != null;
        _overlay.Plaque!.SetAction(cancel!=null);
        _overlay.Busy = cancel == null;
        ChoiceAccess(QuickReload.OpeningOwned && ReloadChoices.Local);
    }
    // Only a native local choice can temporarily uncover its UI. Gameplay requests stay
    // blocked by ReloadBlockPlay; queues, remote choices and native resumption are untouched.
    internal static void ChoiceAccess(bool allowed)=>SetMaskVisible(!(allowed && QuickReload.OpeningOwned && ReloadChoices.Local));
    private static void SetMaskVisible(bool visible)
    {
        if(_overlay!=null && GodotObject.IsInstanceValid(_overlay))_overlay.Visible=visible;
    }
    internal static void ExitTimeout(Action disconnect)
    {
        Progress("返回主菜单超时，对局已隔离。可断开连接并检查清场；若原版仍无响应，请关闭游戏后重新加入。",disconnect);
        FocusExit();
    }
    internal static async void OfferClose(Func<bool> safe)
    {
        if(_overlay is not {} page || NativeUi.Top!=page || !safe())return;
        // Parent-scoped, cancel-first, and never triggered by the watchdog itself.
        try {
            if(await NativeUi.Confirm(page,"返回主菜单仍未完成","已离开房间。可继续等待，也可关闭游戏后重新启动。不会保存未核验的对局。","关闭游戏","PendingExitConfirm") &&
               _overlay==page && GodotObject.IsInstanceValid(page) && !page.IsQueuedForDeletion() && safe())page.GetTree().Quit();
        } catch(Exception ex){GD.PushWarning("[LanCrew] SL exit confirmation unavailable: "+ex.GetType().Name);}
    }
    internal static void ExitRequired(Action exit)
    {
        Progress("当前对局已隔离，清理完成后会自动结束。若清理停滞，请再次返回主菜单；若仍失败，请关闭游戏后从存档管理核对恢复点。",exit);
        FocusExit();
    }
    private static void FocusExit()
    {
        _overlay!.Busy=true; // Escape must neither dismiss the mask nor repeat the exit.
        _cancel!.Text=_cancel.Node.TooltipText="返回主菜单";
        NativeUi.FocusPage(_overlay,_cancel.Node);
    }
    // Joypad input normally stops before GUI dispatch during SL. Route accept only
    // to the focused exit button; never expose the failed world or enable Escape.
    internal static void AcceptExit(InputEvent input)
    {
        if(QuickReload.InputIsolated && _cancelAction!=null && _overlay!=null && NativeUi.Top==_overlay &&
            _overlay.Busy && _cancel!.Node.HasFocus() && input.IsActionPressed("ui_accept"))_cancelAction();
    }
    internal static async void RecoveryNotice(string text,Action recover)
    {
        Hide();NativeUi.Dismiss("QuickSlNotice");
        if(await NativeUi.Confirm(Root,"快速SL已停止",text,"普通续玩恢复…","QuickSlNotice"))recover();
    }
    public static void Hide()
    { if (_overlay != null && GodotObject.IsInstanceValid(_overlay)) _overlay.QueueFree(); _overlay = null; _status = null; _cancel = null; _cancelAction = null; }
    public static void Notice(string text) { Hide(); NativeUi.Dismiss("QuickSlNotice"); _ = NativeUi.Confirm(Root, "快速SL", text, null, "QuickSlNotice"); }
    internal static async void RetryNotice(string text,Action retry)
    {
        Hide();NativeUi.Dismiss("QuickSlNotice");
        if(await NativeUi.Confirm(Root,"快速SL",text,"重新检查并重试","QuickSlNotice"))retry();
    }
    // Only fixed, temporary wait states. Unknown errors and all decisions stay modal.
    internal static bool TemporaryWait(string text)=>text is "快速SL正在进行。" or "原版正在保存，请稍后重试。" or
        "原版正在保存，请稍候再SL。" or "原版正在完成对局入场，请稍候再SL。" or "正在切换场景，请稍候。" or
        "正在切换场景。" or "正在同步对局状态，请稍候再SL。";
    internal static void Blocked(string text){
        if(!TemporaryWait(text)){Notice(text);return;}
        if(LanSession.Active)LanCrew.Plugin.HudToast(text);
        else if(NativeUi.Top==null)LanCrew.Plugin.Toast(NGame.Instance!,text);
    }
    private static (string Reload,string Same,string Random)? _shortcutText;
    private static ReloadShortcut?[] _shortcuts = [null,null,null];
    private static readonly bool[] _pressed = new bool[3];
    internal static bool HotkeyAllowed(bool busy,bool modal,bool typing,bool conflict)=>!busy && !modal && !typing && !conflict;
    internal static bool NativeConflict(ReloadShortcut binding)
    {
        foreach(var action in InputMap.GetActions())foreach(var input in InputMap.ActionGetEvents(action))
            if(input is InputEventKey key && (key.PhysicalKeycode==(Key)((long)Key.F1+binding.FunctionKey-1) ||
                key.Keycode==(Key)((long)Key.F1+binding.FunctionKey-1)) && key.CtrlPressed==binding.Ctrl &&
                key.AltPressed==binding.Alt && key.ShiftPressed==binding.Shift)return true;
        return false;
    }
    internal static bool IsTyping()
    {
        for(Node? focus=Root.GuiGetFocusOwner();focus!=null;focus=focus.GetParent())if(focus is LineEdit or TextEdit)return true;
        return false;
    }
    public static void CheckHotkey()
    {
        // Main-menu polling must not initialize (and persist) settings or query focus.
        if(!LanSession.Active || RunStorage.Solo){if(_shortcutText!=null){_shortcutText=null;Array.Clear(_pressed);}return;}
        var settings=LanSession.Settings;
        var text=(settings.QuickReloadHotkey,settings.SameRestartHotkey,settings.RandomRestartHotkey);
        bool changed=_shortcutText!=text;
        if(changed){
            _shortcutText=text;
            try{_shortcuts=ReloadShortcut.ValidateSet(settings.QuickReloadHotkey,settings.SameRestartHotkey,settings.RandomRestartHotkey);}
            catch(InvalidDataException){_shortcuts=[null,null,null];}
        }
        for(int i=0;i<_shortcuts.Length;i++){
            var binding=_shortcuts[i];
            bool pressed=binding!=null && Input.IsPhysicalKeyPressed((Key)((long)Key.F1+binding.FunctionKey-1)) &&
                Input.IsPhysicalKeyPressed(Key.Ctrl)==binding.Ctrl && Input.IsPhysicalKeyPressed(Key.Alt)==binding.Alt &&
                Input.IsPhysicalKeyPressed(Key.Shift)==binding.Shift;
            bool edge=pressed && !_pressed[i] && !changed;_pressed[i]=pressed;
            if(!edge || !HotkeyAllowed(ReloadCommand.Busy || LanCrew.Plugin.Deciding,
                NativeUi.Top!=null,IsTyping(),NativeConflict(binding!)))continue;
            if(i==0)ReloadCommand.Request();
            else if(LanSession.HostedService!=null && LanSession.Active)_=LanCrew.Plugin.RequestRestart(i==2);
            else Blocked("重开快捷键仅供 LAN 房主使用，请由房主确认并备份。");
        }
    }
}

[HarmonyPatch(typeof(NPauseMenu), nameof(NPauseMenu.OnSubmenuOpened))]
internal static class ReloadPauseButton
{
    private static void Postfix(NPauseMenu __instance)
    {
        if (!LanSession.Active || RunStorage.Solo) return;
        LanCrew.Plugin.TrackPage(__instance);
        var parent = __instance.GetNode<Control>("%ButtonContainer");
        var button = parent.GetNodeOrNull<MegaCrit.Sts2.Core.Nodes.GodotExtensions.NButton>("LanQuickSlButton");
        if (button == null)
        {
            var native=GD.Load<PackedScene>("res://scenes/pause_menu/pause_menu_button.tscn").Instantiate<NPauseMenuButton>();
            native.Name="LanQuickSlButton";parent.AddChild(native);
            native.GetNode<MegaCrit.Sts2.addons.mega_text.MegaLabel>("Label").SetTextAutoSize("快速 SL");
            native.Connect(MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl.SignalName.Released,Callable.From<Control>(_=>ReloadCommand.Request()));
            button=native;
            var before = parent.GetNodeOrNull<Control>("GiveUp") ?? parent.GetNode<Control>("SaveAndQuit");
            parent.MoveChild(button, before.GetIndex());
        }
        button.TooltipText = ReloadCommand.BlockReason() ?? "返回本局最近保存点，保留当前角色。";
        button.SetEnabled(!ReloadCommand.Busy);
        NativeUi.FocusLoop(parent);
    }
}
[HarmonyPatch(typeof(NGame), nameof(NGame._Input))]
internal static class ReloadBlockKeyboard
{
    private static bool Prefix(NGame __instance, InputEvent inputEvent)
    {
        if (RunStorage.Solo) {
            if(inputEvent is InputEventKey key && ReferenceEquals(__instance,NGame.Instance) && SoloShortcut.Handle(__instance,key))return false;
            return true;
        }
        if (LanCrew.Plugin.ChatInput(inputEvent) || NativeUi.HandleInput(inputEvent)) return false;
        if(inputEvent is InputEventJoypadButton)ReloadUi.AcceptExit(inputEvent);
        if (inputEvent is InputEventKey && NativeUi.Top!=null)return false;
        if (!ReloadCommand.Busy || inputEvent is not (InputEventKey or InputEventJoypadButton or InputEventJoypadMotion)) return true;
        // Do not run NGame's global shortcuts, but let the native choice controls receive
        // keyboard navigation/selection. Other gameplay remains rejected at RequestEnqueue.
        if(QuickReload.OpeningOwned && ReloadChoices.Local)return false;
        __instance.GetViewport().SetInputAsHandled(); return false;
    }
}

// The choice exception must not expose other destructive UI paths that bypass the
// action queue (pause-menu quit/abandon and map voting). Native choice/resume handlers
// are deliberately not patched here.
[HarmonyPatch]
internal static class ReloadBlockUnrelated
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        foreach(var name in new[]{"OnGiveUpButtonPressed","OnDisconnectButtonPressed","OnSaveAndQuitButtonPressed"})
            yield return AccessTools.Method(typeof(NPauseMenu),name);
        yield return AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen),"OnMapPointSelectedLocally");
    }
    [HarmonyPriority(Priority.First)]
    private static bool Prefix()=>RunStorage.Solo || !QuickReload.InputIsolated;
}
