using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Earlier idle-phase work, not an ENet worker thread. Rendering, OS suspension and
// a single blocking callback still cannot be preempted. The normal service update
// is moved, not duplicated: early/late callers share one service pass per frame
// while this driver is attached, plus the original transport hard receive budget.
internal static class OwnerTransportLoop
{
    private static readonly AccessTools.FieldRef<ENetClient,ENetConnection?> ClientConnection=
        AccessTools.FieldRefAccess<ENetClient,ENetConnection?>("_connection");
    private static SceneTree? tree;
    private static INetGameService? service;
    private static object? executing; // survives teardown until the matching Harmony finalizer
    private static object? transport;
    private static int thread,borrowedCap;
    private static bool desktop,focused=true,paused;
    private static volatile bool stopping;
    private static long nextFocus;
    private static EarlyTransportGate gate,serviceGate;
    private static BackgroundPollLease lease;
    private static volatile bool enabled=!string.Equals(System.Environment.GetEnvironmentVariable("LANCREW_BACKGROUND_POLL"),"off",StringComparison.OrdinalIgnoreCase);
    internal static bool Enabled=>enabled;
    // Start also calls Stop. A focus notification may span a detach/reattach,
    // even with the same scene tree and service.
    internal static ulong DriverGeneration {get;private set;}=1;
    // Only formatted with the ten-second aggregate; cached state, no engine query.
    internal static string DiagnosticContext(object? current)=>tree==null || !ReferenceEquals(transport,current)
        ? "focus=unknown backgroundGuard=inactive bgCapFps=none"
        : $"focus={(focused?"front":"back")} backgroundGuard={(lease.Held?"held":lease.Yielded?"yielded":!enabled?"off":"inactive")} bgCapFps={(lease.Held?borrowedCap.ToString(System.Globalization.CultureInfo.InvariantCulture):"none")}" +
          (lease.Held?$" bgSleepUsec={lease.OriginalSleep}/{lease.BorrowedSleep}":"");
    internal static void SetEnabled(bool value)
    {
        enabled=value;
        // A caller from another thread only changes the switch. All engine work
        // waits for the owner, with no task, native object sharing or busy wakeup.
        if(tree!=null && thread==System.Environment.CurrentManagedThreadId)TryRefresh();
    }
    internal static void Start()
    {
        Stop();
        if(tree!=null || !LanSession.Active)return; // foreign-thread Stop is still pending
        INetGameService? current=null;object? native=null;
        if(LanSession.HostedService is {IsConnected:true,NetHost:ENetHost host} hosted && AdmissionTransport.Connection(host)!=null){current=hosted;native=host;}
        else if(LanSession.ClientService is NetClientGameService {IsConnected:true,NetClient:ENetClient client} joined && ClientConnection(client)!=null){current=joined;native=client;}
        if(current==null || native==null)return;
        try{
            if(OS.GetThreadCallerId()!=OS.GetMainThreadId())return;
            tree=Engine.GetMainLoop() as SceneTree;
            if(tree==null)return;
            thread=System.Environment.CurrentManagedThreadId;service=current;transport=native;
            desktop=(OS.GetName() is "Windows" or "Linux" or "macOS") &&
                !DisplayServer.GetName().Equals("headless",StringComparison.OrdinalIgnoreCase) && !OS.HasFeature("editor");
            focused=!desktop || DisplayServer.WindowIsFocused();paused=false;stopping=false;nextFocus=0;gate=serviceGate=default;
            TransportObservation.Bind(native);
            tree.ProcessFrame+=Tick;tree.Root.TreeExiting+=Stop;
            TryRefresh();
        }catch{Stop();Warn();}
    }
    private static bool Current()=>transport!=null && service is {IsConnected:true} && TransportObservation.Owns(transport);
    internal static void Stop()
    {
        if(tree!=null && thread!=0 && thread!=System.Environment.CurrentManagedThreadId){stopping=true;return;}
        DriverGeneration++;
        try{Refresh(false);}catch{
            // Direct Stop (leave/quit) may itself be the first failed write.
            try{Refresh(false);}catch{Warn();}
        }
        var previous=tree;
        tree=null;service=null;transport=null;thread=0;gate=serviceGate=default;nextFocus=0;stopping=false;
        if(previous==null)return;
        try{if(GodotObject.IsInstanceValid(previous)){previous.ProcessFrame-=Tick;previous.Root.TreeExiting-=Stop;}}catch{Warn();}
    }
    internal static bool AllowService(object instance,out bool entered)
    {
        entered=false;
        if(ReferenceEquals(executing,instance))return false;
        if(tree==null || !ReferenceEquals(service,instance))return true;
        if(thread!=System.Environment.CurrentManagedThreadId || executing!=null)return false;
        if(!Current())return true;
        entered=serviceGate.Enter(Engine.GetProcessFrames());
        if(entered)executing=instance;
        return entered;
    }
    internal static void FinishService(object instance,bool entered)
    {
        if(!entered || !ReferenceEquals(executing,instance))return;
        executing=null;
        if(ReferenceEquals(service,instance))serviceGate.Exit();
    }
    private static void Tick()
    {
        if(thread!=System.Environment.CurrentManagedThreadId)return;
        if(!Current()){Stop();return;}
        var frame=Engine.GetProcessFrames();
        if(!gate.Enter(frame))return;
        var target=service;
        try{
            if(stopping){
                // QuickReload.Tick may already have pumped this recovery frame.
                // Restore the lease now, but detach only on an unused frame.
                if(serviceGate.Used(frame))Refresh(false);
                else Stop();
                return;
            }
            var now=System.Environment.TickCount64;
            if(desktop && now>=nextFocus){nextFocus=now+250;focused=DisplayServer.WindowIsFocused();}
            Refresh(Protect());
            OutboundBatch.FlushPending();
            if(ReferenceEquals(target,service) && Current())target!.Update();
        }catch{
            // Preserve this frame's service ticket if Update partially ran before
            // throwing. Detach next Tick, not before the late native caller.
            if(ReferenceEquals(target,service))StopAfterFrame();
            Warn();
        }finally{if(ReferenceEquals(target,service))gate.Exit();}
    }
    private static void StopAfterFrame()
    {
        stopping=true;
        // A failed setter or focus handler must not erase a live service ticket.
        try{Refresh(false);}catch{ /* lease retains rollback evidence for Tick */ }
    }
    private static bool Protect()=>BackgroundPollLease.Required(enabled,desktop,focused,paused,
        !stopping && Current() && ReferenceEquals(transport,LanSession.HostedService?.NetHost));
    private static void TryRefresh(){try{Refresh(Protect());}catch{StopAfterFrame();Warn();}}
    private static void Refresh(bool required)
    {
        if(!required && !lease.Held){lease.Step(false,default);return;}
        var before=new BackgroundEngineState(Engine.MaxFps,OS.LowProcessorUsageMode,OS.LowProcessorUsageModeSleepUsec);
        var previous=lease;
        var after=lease.Step(required,before);
        try{
            // Bound rendering before disabling idle throttling. No sleeping or
            // persistent setting writes, and no unbounded render interval.
            if(!before.LowProcessor && after.LowProcessor)OS.LowProcessorUsageMode=true;
            if(before.SleepUsec<after.SleepUsec)OS.LowProcessorUsageModeSleepUsec=after.SleepUsec;
            if(before.MaxFps!=after.MaxFps)Engine.MaxFps=after.MaxFps;
            if(before.SleepUsec>after.SleepUsec)OS.LowProcessorUsageModeSleepUsec=after.SleepUsec;
            if(before.LowProcessor && !after.LowProcessor)OS.LowProcessorUsageMode=false;
            borrowedCap=lease.Held?after.MaxFps:0;
        }catch{
            // A partial release must keep its compare-and-restore evidence so
            // Stop can retry the remaining field without overwriting new values.
            if(previous.Held)lease=previous;
            throw;
        }
    }
    internal static bool FocusEvent(int what)=>what is (int)MainLoop.NotificationApplicationFocusIn or
        (int)MainLoop.NotificationApplicationFocusOut or (int)MainLoop.NotificationApplicationPaused or
        (int)MainLoop.NotificationApplicationResumed or (int)Node.NotificationWMCloseRequest;
    internal static void BeforeFocus(int what)
    {
        if(tree==null || !FocusEvent(what) || thread!=System.Environment.CurrentManagedThreadId)return;
        // Let the native handler save/restore its OWN state, never our borrowed cap.
        try{Refresh(false);}catch{StopAfterFrame();Warn();}
    }
    internal static void AfterFocus(int what,bool failed)
    {
        if(tree==null || !FocusEvent(what) || thread!=System.Environment.CurrentManagedThreadId)return;
        if(what==(int)Node.NotificationWMCloseRequest){Stop();return;}
        if(failed){StopAfterFrame();return;}
        if(what==(int)MainLoop.NotificationApplicationFocusOut)focused=false;
        if(what==(int)MainLoop.NotificationApplicationFocusIn)focused=true;
        if(what==(int)MainLoop.NotificationApplicationPaused)paused=true;
        if(what==(int)MainLoop.NotificationApplicationResumed)paused=false;
        nextFocus=0;TryRefresh();
    }
    internal static void AddToggle(Node root,NetHostGameService host)
    {
        if(!desktop || root.HasNode("LanBackgroundPolling"))return;
        var toggle=new CheckButton{Name="LanBackgroundPolling",Text="后台轮询保障",ButtonPressed=Enabled,
            TooltipText="仅本机桌面 LAN 房主失焦时临时保障轮询，后台最高 30 FPS（保留更低限帧）。\n不修改前台/本体偏好；回前台、离房或关闭即撤销。\n本次程序内生效；不能唤醒 OS 挂起或消除阻塞。"};
        LanCrew.Plugin.Paint(toggle,size:20);root.AddChild(toggle);
        toggle.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopRight);
        toggle.OffsetLeft=-266;toggle.OffsetRight=-28;toggle.OffsetTop=174;toggle.OffsetBottom=224;
        toggle.Toggled+=value=>{if(ReferenceEquals(LanSession.HostedService,host))SetEnabled(value);};
        void Remove(MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo _){if(GodotObject.IsInstanceValid(toggle))toggle.QueueFree();}
        host.Disconnected+=Remove;toggle.TreeExiting+=()=>host.Disconnected-=Remove;
    }
    private static void Warn(){try{Console.WriteLine("[LanCrew Transport] early scheduling/temporary background lease unavailable; native path retained");}catch{}}
}

[HarmonyPatch]
internal static class ServiceUpdatePhase
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(NetHostGameService),nameof(NetHostGameService.Update));
        yield return AccessTools.Method(typeof(NetClientGameService),nameof(NetClientGameService.Update));
    }
    private static bool Prefix(object __instance,out bool __state)=>OwnerTransportLoop.AllowService(__instance,out __state);
    private static void Finalizer(object __instance,bool __state)=>OwnerTransportLoop.FinishService(__instance,__state);
}

[HarmonyPatch(typeof(NBackgroundModeHandler),nameof(NBackgroundModeHandler._Notification))]
internal static class HostBackgroundFocus
{
    private static void Prefix(int what,out ulong __state)
    {
        __state=OwnerTransportLoop.DriverGeneration;
        OwnerTransportLoop.BeforeFocus(what);
    }
    private static void Finalizer(int what,ulong __state,Exception? __exception)
    {
        if(__state==OwnerTransportLoop.DriverGeneration)OwnerTransportLoop.AfterFocus(what,__exception!=null);
    }
}
