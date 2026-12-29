using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Only the host cleanup inside this invocation of OnEnded can consume a delete ticket.
// The native abandon path may disconnect and return the slot before OnEnded runs.
[HarmonyPatch(typeof(RunManager), nameof(RunManager.OnEnded))]
internal static class EndingDeletion
{
    private static readonly ConditionalWeakTable<NetHostGameService, object> Hosts = new();
    internal static void Remember(NetHostGameService service) => Hosts.GetOrCreateValue(service);
    internal static bool Known(object? service) => service is NetHostGameService host && Hosts.TryGetValue(host, out _);
    // A continuation may run after this singleton has already been reused by another world.
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(RunManager __instance) => LanAbandon.Current?.SameWorld(__instance) ?? true;
    [ThreadStatic] internal static Bound? Deleting; // synchronous SaveManager -> RunSaveManager call only

    internal sealed class Bound(RunManager manager, NetHostGameService host, WorkingSaveLease slot, RunEntry entry)
    {
        private readonly string scope = RunStorage.Scope;
        private readonly string session = AdmissionTransport.Session;
        private readonly long generation = SaveLibrary.ArchiveGeneration;
        private readonly ulong epoch = QuickReload.Epoch;
        private WorkingSaveLease.Ticket ticket = slot.BeginWrite();
        private int next;
        private void RequireCurrent()
        {
            if (!LanSession.Active || !ReferenceEquals(host, LanSession.HostedService) || !ReferenceEquals(manager.NetService, host) ||
                !ReferenceEquals(slot, RunStorage.Slot) || scope != RunStorage.Scope || slot.WorkingPath != SaveLibrary.WorkingPath ||
                generation != SaveLibrary.ArchiveGeneration || epoch != QuickReload.Epoch || session != AdmissionTransport.Session ||
                entry.Owner != LanSession.Settings.PlayerId || SaveLibrary.ActiveEntry is not {} active || !RunCatalog.SameRevision(entry, active))
                throw new IOException("结算期间房间、配置档或存档已变化，已停止删除多人工作档。");
        }
        internal void Check(SerializableRun run)
        {
            RequireCurrent();
            SaveLibrary.RequireSource(entry, run);
            slot.BeforeRotation(ticket, ticket.Current, null);
        }
        internal void Remove(ISaveStore store, string path)
        {
            var backup = next++ == 1;
            var local = RunStorage.RequireLocal(store);
            if (next > 2 || !RunStorage.SamePath(RunStorage.NativePath(local, path), slot.WorkingPath + (backup ? ".backup" : "")))
                throw new IOException("原生删除目标与借用的工作槽不符。");
            // This lease has no authority over a remote cloud object.
            ticket = slot.DeleteEndingFile(ticket, backup, RequireCurrent, suffix => local.DeleteFile(path + suffix));
        }
    }

    internal sealed record Capture(Bound? Bound);
    internal static Capture? Begin(RunManager manager)
    {
        if (LanAbandon.Current is {} origin) return LanSession.Active ? origin.Deletion : new(null);
        return CaptureHost(manager);
    }
    internal static Capture? CaptureHost(RunManager manager)
    {
        if (manager.NetService is not NetHostGameService host || !LanSession.Active && !Known(host)) return null;
        try
        {
            if (RunStorage.Slot is {} slot && SaveLibrary.ActiveEntry is {} entry && ReferenceEquals(host, LanSession.HostedService))
                return new(new(manager, host, slot, entry));
        }
        catch (Exception ex) { Warn(ex); }
        return new(null); // LAN host without a live lease must never fall back to vanilla cleanup.
    }
    internal static void Delete(SaveManager saves, Capture? capture, SerializableRun run)
    {
        if (capture == null) { saves.DeleteCurrentMultiplayerRun(); return; }
        if (capture.Bound is not {} bound || Deleting != null || saves.CurrentRunSaveTask is {IsCompleted:false}) return;
        try
        {
            bound.Check(run);
            Deleting = bound;
            saves.DeleteCurrentMultiplayerRun();
        }
        catch (Exception ex) { Warn(ex); } // let history, failure choices and exit still complete
        finally { Deleting = null; }
    }
    private static void Warn(Exception ex) => Console.Error.WriteLine("[LanCrew] 多人结算清理中止，已保留原件保护记录：" + ex.Message);

    // Keep the exact ToSave result used by the game, without serializing the world again.
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var capture = generator.DeclareLocal(typeof(Capture));
        var run = generator.DeclareLocal(typeof(SerializableRun));
        yield return new(OpCodes.Ldarg_0);
        yield return CodeInstruction.Call(typeof(EndingDeletion), nameof(Begin));
        yield return new(OpCodes.Stloc, capture);
        int saves = 0, deletes = 0;
        foreach (var op in instructions)
        {
            if (op.Calls(AccessTools.Method(typeof(SaveManager), nameof(SaveManager.DeleteCurrentMultiplayerRun))))
            {
                if (saves != 1) throw new InvalidProgramException("OnEnded.ToSave");
                yield return new CodeInstruction(OpCodes.Ldloc, capture).MoveLabelsFrom(op);
                yield return new(OpCodes.Ldloc, run);
                yield return CodeInstruction.Call(typeof(EndingDeletion), nameof(Delete));
                deletes++;
                continue;
            }
            yield return op;
            if (op.Calls(AccessTools.Method(typeof(RunManager), nameof(RunManager.ToSave))))
            {
                yield return new(OpCodes.Dup);
                yield return new(OpCodes.Stloc, run);
                saves++;
            }
        }
        if (deletes != 1) throw new InvalidProgramException("OnEnded.DeleteCurrentMultiplayerRun");
    }
}

// RunAbandoned starts asynchronous deaths before StopHost raises Disconnected inline.
// AsyncLocal flows into those deaths only. The caller can start another world immediately.
[HarmonyPatch(typeof(RunLobby), nameof(RunLobby.AbandonRun))]
internal static class LanAbandon
{
    internal sealed class Origin(RunManager manager, RunLobby lobby, NetHostGameService host)
    {
        internal readonly EndingDeletion.Capture Deletion = EndingDeletion.CaptureHost(manager) ?? new(null);
        private readonly RunState? state = manager.DebugOnlyGetState();
        private readonly string scope = RunStorage.Scope;
        private readonly string path = SaveLibrary.WorkingPath;
        private readonly string room = AdmissionTransport.Session;
        private readonly ulong epoch = QuickReload.Epoch;
        private readonly WorkingSaveLease? lease = RunStorage.Slot;
        internal bool SameWorld(RunManager current) => ReferenceEquals(manager,current) && state != null &&
            ReferenceEquals(state,current.DebugOnlyGetState()) && ReferenceEquals(host,current.NetService) &&
            ReferenceEquals(lobby,current.RunLobby) && scope == RunStorage.Scope && path == SaveLibrary.WorkingPath &&
            (LanSession.Active ? ReferenceEquals(host,LanSession.HostedService) && room == AdmissionTransport.Session &&
                epoch == QuickReload.Epoch && ReferenceEquals(lease,RunStorage.Slot) :
                RunStorage.Slot == null || ReferenceEquals(lease,RunStorage.Slot));
    }
    private static readonly AsyncLocal<Origin?> Pending = new();
    internal static Origin? Current => Pending.Value;
    private static bool Prefix(RunLobby __instance, object ____netService, out Origin? __state)
    {
        __state = null;
        if (____netService is not NetHostGameService host || !EndingDeletion.Known(host) && !ReferenceEquals(host,LanSession.HostedService)) return true;
        var manager = RunManager.Instance;
        if (!LanSession.Active || !ReferenceEquals(host,LanSession.HostedService) || !ReferenceEquals(host,manager.NetService) ||
            !ReferenceEquals(__instance,manager.RunLobby) || Current != null || manager.IsAbandoned) return false;
        Pending.Value = __state = new(manager,__instance,host);
        return true;
    }
    private static void Finalizer(Origin? __state)
    {
        if (__state != null && Current == __state) Pending.Value = null;
    }
}

[HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.DeleteCurrentMultiplayerRun))]
internal static class GuardEndingFiles
{
    private static void Remove(ISaveStore store, string path)
    {
        if (EndingDeletion.Deleting is {} bound) { bound.Remove(store, path); return; }
        if (LanAbandon.Current != null || RunManager.Instance.IsAbandoned && EndingDeletion.Known(RunManager.Instance.NetService)) return;
        // During LAN play, keep the active profile protected even if its lease
        // is missing. Independent profiles retain their native deletion path.
        if (LanSession.Active)
        {
            var target = RunStorage.NativePath(store, path);
            if (RunStorage.SamePath(target, SaveLibrary.WorkingPath) || RunStorage.SamePath(target, SaveLibrary.WorkingPath + ".backup")) return;
        }
        if (RunStorage.ProtectedSlot(store, path)) return;
        store.DeleteFile(path);
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        int calls = 0;
        foreach (var op in instructions)
        {
            if (op.Calls(AccessTools.Method(typeof(ISaveStore), nameof(ISaveStore.DeleteFile))))
            {
                op.opcode = OpCodes.Call;
                op.operand = AccessTools.Method(typeof(GuardEndingFiles), nameof(Remove));
                calls++;
            }
            yield return op;
        }
        if (calls != 2) throw new InvalidProgramException("RunSaveManager.DeleteCurrentMultiplayerRun");
    }
}
