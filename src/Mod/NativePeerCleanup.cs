using System.Collections;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;

namespace Sts2LanCoop.Mod;

// Keep the fallback for peers already terminal before the next service call.
// Notify the existing service/lobby through its native disconnect API; no packet format changes.
[HarmonyPatch(typeof(ENetHost), nameof(ENetHost.Update))]
internal static class NativePeerCleanup
{
    private static readonly FieldInfo Connections = AccessTools.Field(typeof(ENetHost), "_connectedPeers")
        ?? throw new MissingFieldException("ENetHost._connectedPeers");
    private static readonly Type ConnectionType = typeof(ENetHost).GetNestedType("ClientConnection", BindingFlags.NonPublic)
        ?? throw new MissingMemberException("ENetHost.ClientConnection");
    private static readonly FieldInfo Peer = AccessTools.Field(ConnectionType, "peer")
        ?? throw new MissingFieldException("ClientConnection.peer");
    private static readonly FieldInfo Slot = AccessTools.Field(ConnectionType, "netId")
        ?? throw new MissingFieldException("ClientConnection.netId");
    internal static bool Owns(ENetHost host,ulong slot,ENetPacketPeer? peer)
    {
        if(peer==null)return false;
        foreach(var connection in (IEnumerable)Connections.GetValue(host)!)
            if(ReferenceEquals(Peer.GetValue(connection),peer))return (ulong)Slot.GetValue(connection)! == slot;
        return false;
    }
    private static readonly FieldInfo Handshakes = AccessTools.Field(typeof(ENetHost),"_receivedHandshakes");
    private static readonly FieldInfo PendingConnection = AccessTools.Field(Handshakes.FieldType.GetGenericArguments()[0],"conn");
    // v0.115.0 leaves even consumed handshake records in the native list.
    internal static void DropHandshake(ENetHost host,ENetPacketPeer peer)
    {
        var list=(IList)Handshakes.GetValue(host)!;
        for(int i=list.Count-1;i>=0;i--)
            if (ReferenceEquals(Peer.GetValue(PendingConnection.GetValue(list[i])),peer))list.RemoveAt(i);
    }
    private static readonly Action<ENetHost,ENetPacketPeer> Notify = AccessTools.Method(typeof(ENetHost),"HandleTransportDisconnect")
        .CreateDelegate<Action<ENetHost,ENetPacketPeer>>();

    internal static void Disconnected(ENetHost host,ENetPacketPeer peer)
    {
        if (!LanSession.Active || !ReferenceEquals(LanSession.HostedService?.NetHost,host)) return;
        AdmissionTransport.Forget(peer); // Also release a consumed claim before native handshake completion.
        DropHandshake(host,peer);
        // Match the transport object, never just a reusable slot. The native handler
        // drops its peer and raises ClientDisconnected once, even if a sweep raced us.
        foreach(var connection in (IEnumerable)Connections.GetValue(host)!)
        {
            if (!ReferenceEquals(Peer.GetValue(connection),peer)) continue;
            Notify(host,peer);
            return;
        }
    }

    [HarmonyPrefix]
    private static void BeforeUpdate(ENetHost __instance) => Sweep(__instance);

    [HarmonyPostfix]
    private static void AfterUpdate(ENetHost __instance) => Sweep(__instance);

    // Normal disconnect events are still handled immediately by AdmissionTransport.
    private static WeakReference<ENetHost>? lastHost;
    private static long nextSweep;
    private static void Sweep(ENetHost host)
    {
        if (!LanSession.Active || LanSession.HostedService?.NetHost != host || !host.IsConnected) return;
        long now=System.Environment.TickCount64;
        if(lastHost==null||!lastHost.TryGetTarget(out var previous)||!ReferenceEquals(previous,host))lastHost=new(host);
        else if(now<nextSweep)return;
        nextSweep=now+50;
        List<object>? dead = null;
        foreach (var connection in (IEnumerable)Connections.GetValue(host)!)
        {
            var peer = (ENetPacketPeer)Peer.GetValue(connection)!;
            if (!GodotObject.IsInstanceValid(peer) || peer.GetState() is
                ENetPacketPeer.PeerState.Disconnected or ENetPacketPeer.PeerState.Zombie)
                (dead ??= []).Add(connection);
        }
        // Disconnect invokes callbacks which mutate native lists; never do so inside enumeration.
        if (dead == null) return;
        foreach (var connection in dead)
        {
            Disconnected(host,(ENetPacketPeer)Peer.GetValue(connection)!);
        }
    }
}
