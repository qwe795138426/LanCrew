using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Keep ENet on the owning thread. Limit the native loop before dequeue, never after:
// withheld packets are still in ENet, in the original order, including disconnects.
[HarmonyPatch(typeof(ENetClient),nameof(ENetClient.Update))]
internal static class ClientPump
{
    private static ReceiveBudget budget;
    private static ENetClient? owner,scope;
    private static int depth;
    private static TransportObservation.Stamp dispatch;
    // Keep the in-flight scope until its finalizer. Teardown from a callback must
    // not turn the remainder of the old native loop into an unguarded TryService.
    internal static void Reset(){owner=null;budget=default;dispatch=default;}
    private static bool Current(ENetClient client)=>LanSession.Active &&
        LanSession.ClientService is NetClientGameService live && ReferenceEquals(live.NetClient,client);

    private static bool Prefix(ENetClient __instance,out bool __state)
    {
        __state=false;
        if(ReferenceEquals(scope,__instance))return false;
        if(!Current(__instance))return true;
        if(depth!=0)return false;
        if(!ReferenceEquals(owner,__instance)){Reset();owner=__instance;}
        scope=__instance;depth=1;__state=true;
        TransportObservation.Bind(__instance);
        budget.Begin(Engine.GetProcessFrames(),Stopwatch.GetTimestamp());
        return true;
    }
    private static void Finalizer(ENetClient __instance,bool __state)
    {
        if(!__state || !ReferenceEquals(scope,__instance))return;
        try{
            if(!ReferenceEquals(owner,__instance) || !Current(__instance))return;
            FinishDispatch(__instance);
            var end=Stopwatch.GetTimestamp();
            var limited=!budget.Available(end);
            budget.Pause(end);
            TransportObservation.Slice(__instance,limited,budget.Recovering);
        }finally{depth=0;scope=null;dispatch=default;}
    }
    private static bool Poll(ENetConnection connection,out ENetServiceData? output,ENetClient client)
    {
        if(!ReferenceEquals(scope,client))return connection.TryService(out output);
        output=null;
        if(depth!=1 || !ReferenceEquals(owner,client))return false;
        FinishDispatch(client);
        if(!Current(client) || !budget.TryHostPoll(Stopwatch.GetTimestamp()))return false;
        if(!TransportObservation.Poll(connection,out output,client))return false;
        budget.Count(output?.packetData?.Length??0);
        dispatch=TransportObservation.Begin(client);
        return true;
    }
    private static void FinishDispatch(ENetClient client)
    {
        if(dispatch.Generation==0)return;
        TransportObservation.Dispatched(client,dispatch);dispatch=default;
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var poll=AccessTools.Method(typeof(ENetConnectionExtension),nameof(ENetConnectionExtension.TryService));
        var body=code.ToList();
        // Leave other builds/modded loops alone rather than guessing at their control flow.
        if(body.Count(i=>i.Calls(poll))!=1){foreach(var op in body)yield return op;yield break;}
        foreach(var op in body){
            if(!op.Calls(poll)){yield return op;continue;}
            yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(op).MoveBlocksFrom(op);
            yield return CodeInstruction.Call(typeof(ClientPump),nameof(Poll));
        }
    }
}

// Coalesce a burst into one deferred flush. No per-packet tasks, no background access
// to native objects. ENet still does its ordinary servicing if a flush is skipped.
[HarmonyPatch]
internal static class OutboundBatch
{
    private static readonly FlushGate gate=new();
    private static IEnumerable<MethodBase> TargetMethods(){
        yield return AccessTools.Method(typeof(ENetClient),nameof(ENetClient.SendMessageToHost));
        yield return AccessTools.Method(typeof(ENetHost),nameof(ENetHost.SendMessageToClient));
    }
    private static DeferredFlush? callback;
    private static long nextWarning;
    internal static void Reset(){gate.Reset();callback=null;}
    private static void Prefix(object __instance,out TransportObservation.Stamp __state)=>__state=TransportObservation.Begin(__instance);
    private static void Finalizer(object __instance,int length,TransportObservation.Stamp __state,Exception? __exception)=>
        TransportObservation.Sent(__instance,__state,length,__exception!=null);
    private static void Postfix(object __instance,ENetConnection? ____connection)
    {
        if(____connection==null || !TransportObservation.Owns(__instance) || OS.GetThreadCallerId()!=OS.GetMainThreadId())return;
        if(!gate.Schedule(Engine.GetProcessFrames(),out var ticket))return;
        try{
            if(callback==null || !callback.Matches(__instance,____connection))callback=new(__instance,____connection);
            callback.Queue(ticket,TransportObservation.Begin(__instance));
        }catch(Exception){gate.Take(ticket);Warn();}
    }
    // A delayed deferred callback can also be serviced at the next early idle pass.
    // Both paths consume the SAME 0.8.4 gate; never add another flush per burst.
    internal static void FlushPending()=>callback?.Run();
    private sealed class DeferredFlush
    {
        private readonly object transport;
        private readonly ENetConnection connection;
        private readonly Callable wake;
        private ulong ticket;
        private TransportObservation.Stamp queuedAt;
        internal DeferredFlush(object transport,ENetConnection connection)
        {
            this.transport=transport;this.connection=connection;wake=Callable.From(Run);
        }
        internal bool Matches(object candidate,ENetConnection native)=>ReferenceEquals(transport,candidate) && ReferenceEquals(connection,native);
        internal void Queue(ulong next,TransportObservation.Stamp queued){ticket=next;queuedAt=queued;wake.CallDeferred();}
        internal void Run()
        {
            // One reusable wakeup per connection, no per-frame closure. An old
            // wakeup may service the current ticket, but NEVER a replacement room.
            if(!ReferenceEquals(callback,this) || !gate.Take(ticket))return;
            if(!TransportObservation.Owns(transport) || !GodotObject.IsInstanceValid(connection))return;
            var began=TransportObservation.Begin(transport);
            try{connection.Flush();}catch(Exception){Warn();}
            finally{TransportObservation.Flushed(transport,queuedAt,began);}
        }
    }
    private static void Warn()
    {
        var now=System.Environment.TickCount64;if(now<nextWarning)return;nextWarning=now+5000;
        try{Console.WriteLine("[LanCrew Transport] deferred flush unavailable; native servicing unchanged");}catch{}
    }
}
