using System.Security.Cryptography;
using System.Text;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

internal static partial class RunStorage
{
    private static WorkingSaveLease? _slot;
    internal static WorkingSaveLease? Slot => _slot;
    private static readonly AsyncLocal<NativeWrite?> Writing = new();
    private sealed record ReturningSlot(WorkingSaveLease Lease, object Host, string Session, ulong Epoch, Task Pending);
    private static ReturningSlot? returning;
    // Capture before LanSession clears the service and resets admission. Only a write
    // started under that host can finish, and only until the original save task settles.
    internal static void BeginReturn(object host)
    {
        if (_slot is {} slot && SaveManager.Instance.CurrentRunSaveTask is { IsCompleted:false } task)
            returning = new(slot, host, AdmissionTransport.Session, QuickReload.Epoch, task);
    }
    public static string PathFor(bool multiplayer) => multiplayer ? SaveLibrary.WorkingPath : throw new ArgumentException(nameof(multiplayer));
    private static string ScopeFor(string file) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetDirectoryName(file)!)))[..16];
    public static string Scope => ScopeFor(PathFor(true));
    // Launch and teardown can be outside IsInProgress; the installed service still owns input and waits.
    public static bool Solo => RunManager.Instance.NetService?.Type == NetGameType.Singleplayer;
    public static string Key(SerializableRun run) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{run.StartTime}|{run.SerializableRng.Seed}|{run.GameMode}|{run.PlatformType}|" +
        string.Join(";", run.Players.OrderBy(p => p.NetId).Select(p => $"{p.NetId}:{p.CharacterId}")))));
    private static string JournalPath(string scope) => ProjectSettings.GlobalizePath($"user://sts2_lan_coop/working/{scope}.json");
    public static WorkingSaveLease Lease => new(JournalPath(Scope), PathFor(true));
    internal static void AcquireLanSlot(WorkingSaveLease.Snapshot approved)
    {
        var lease = Lease;
        try { lease.Acquire(approved); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new IOException("多人工作档保护失败，已停止切换。" + ex.Message, ex); }
        returning = null;
        _slot = lease;
    }
    // Each SaveRun has its own async execution context. A write hook supplies intent only.
    // It is never sufficient authority to replace the slot (even during SL).
    internal sealed class NativeWrite(WorkingSaveLease lease, WorkingSaveLease.Ticket ticket, SerializableRun save)
    {
        internal readonly NativeWrite? Parent = Writing.Value;
        internal readonly string Source = Key(save);
        internal readonly long SaveTime = save.SaveTime;
        internal readonly string Path = SaveLibrary.WorkingPath;
        private readonly string scope = Scope;
        private readonly long generation = SaveLibrary.ArchiveGeneration;
        private readonly object? host = LanSession.HostedService;
        private readonly RunEntry? entry = SaveLibrary.ActiveEntry;
        private readonly string session = AdmissionTransport.Session;
        private readonly ulong epoch = QuickReload.Epoch;
        private readonly int reloads = save.NumReloads;
        private WorkingSaveLease.Pair before = ticket.Current;
        private WorkingSaveLease.Pair rotating = ticket.Current;
        private byte[]? last;
        internal bool SameCount(SerializableRun run) => run.NumReloads == reloads;
        internal bool Returning => !LanSession.Active && entry != null && returning is {Pending.IsCompleted:false} drain &&
            ReferenceEquals(drain.Lease,lease) && ReferenceEquals(drain.Host,host) && drain.Session == session && drain.Epoch == epoch;
        internal bool Current => host != null && (Returning || LanSession.Active && ReferenceEquals(host,LanSession.HostedService) &&
            session == AdmissionTransport.Session && epoch == QuickReload.Epoch) && Path == lease.WorkingPath &&
            ReferenceEquals(lease,_slot) && generation == SaveLibrary.ArchiveGeneration && scope == Scope && Path == SaveLibrary.WorkingPath &&
            (entry == null ? SaveLibrary.ActiveEntry == null : SaveLibrary.ActiveEntry is {} current && RunCatalog.SameRevision(entry, current));
        internal void Observe(byte[] bytes)
        {
            if (!Current) throw new IOException("多人保存会话已变化，已停止写入工作档。");
            string? priorHash = null;
            if (last != null)
            {
                // A second write rotates the intermediate native payload into the backup.
                var prior = SaveLibrary.Decode(last);
                if (Key(prior) != Source || prior.SaveTime != SaveTime || !SameCount(prior)) throw new IOException("多人备份来源不一致，已停止写入。");
                priorHash = Convert.ToHexString(SHA256.HashData(last));
            }
            SaveLibrary.RequireWritable(Source);
            before = rotating = lease.BeforeRotation(ticket, before, priorHash);
            last = bytes.ToArray(); // Native appenders may reuse the buffer.
        }
        internal void Install(bool backup)
        {
            if (!Current || last == null) throw new IOException("多人保存会话已变化，已停止替换工作档。");
            SaveLibrary.RequireWritable(Source);
            var hash = backup ? before.Main : Convert.ToHexString(SHA256.HashData(last));
            rotating = lease.Install(ticket, rotating, backup, hash ?? throw new IOException("缺少轮换来源。"));
        }
        internal (byte[] Bytes, string Hash) ReadBack()
        {
            var bytes = File.ReadAllBytes(Path);
            if (last == null || !bytes.AsSpan().SequenceEqual(last))
                throw new IOException("多人工作档与本次原生写入不一致，已保留原件和现场文件。");
            return (bytes, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        internal void Authorize(string hash)
        {
            if (!Current) throw new IOException("多人保存会话已变化，已保留工作档。");
            SaveLibrary.RequireWritable(Source);
            lease.ObserveHash(ticket, before, hash);
        }
    }
    internal static NativeWrite? TrackNativeSave(SerializableRun save, bool multiplayer)
    {
        if (!multiplayer) return null;
        QueuedLanSave.RequireCurrent();
        if (!LanSession.Active) return null;
        if (LanSession.HostedService == null) throw new IOException("没有有效的 LAN 房主，已停止多人保存。");
        var lease = _slot ?? throw new IOException("缺少多人工作槽保护记录，已停止保存。");
        return Writing.Value = new NativeWrite(lease, lease.BeginWrite(), save);
    }
    internal static void EndNativeSave(NativeWrite? write)
    {
        if (write != null && Writing.Value == write) Writing.Value = write.Parent;
    }
    internal static string NativePath(ISaveStore store, string path) => ProjectSettings.GlobalizePath(store.GetFullPath(path));
    internal static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static NativeWrite? Target(GodotFileIo store, string path, bool backup)
    {
        var name = RunSaveManager.multiplayerRunSaveFileName + (backup ? ".backup" : "");
        if (!string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase)) return null;
        if (Writing.Value is not {} write)
        {
            if (ProtectedSlot(store, path))
                throw new IOException("多人工作档写入缺少本次保存的授权。");
            return null;
        }
        if (!SamePath(NativePath(store, path), write.Path + (backup ? ".backup" : "")))
            throw new IOException("多人原生写入路径已变化，已停止保存。");
        return write;
    }
    public static void ObserveNativeWrite(GodotFileIo store, string path, byte[] bytes)
    {
        if (path.EndsWith(".backup", StringComparison.OrdinalIgnoreCase) && Target(store, path, true) != null)
            throw new IOException("多人备份只能由原生主档轮换生成。");
        Target(store, path, false)?.Observe(bytes);
    }
    internal static bool Rename(GodotFileIo store, string source, string destination)
    {
        var backup = destination.EndsWith(".backup", StringComparison.OrdinalIgnoreCase);
        if (Target(store, destination, backup) is not {} write) return true;
        if (!SamePath(NativePath(store, source), NativePath(store, destination) + ".tmp")) throw new IOException("原生临时文件路径不符。");
        write.Install(backup);
        return false;
    }
    public static string ResolveWorkingConflict()
    {
        RequireIdle();
        return Lease.PreserveConflictAndRestore(ProjectSettings.GlobalizePath($"user://sts2_lan_coop/working-conflicts/{Scope}"));
    }
    internal static void RecoverMultiplayerSlot()
    {
        if (SaveManager.Instance.CurrentRunSaveTask is { IsCompleted: false }) throw new IOException("请等待当前保存完成后再恢复工作存档。");
        if (!LanSession.Active && Lease.Exists) Lease.Restore();
    }
    public static async Task ReleaseLanSlot()
    {
        var scope = Scope; var lease = _slot;
        if (lease == null) return;
        var drain = returning;
        try
        {
            if ((drain?.Pending ?? SaveManager.Instance.CurrentRunSaveTask) is { } pending)
            {
                try { await pending; }
                catch (Exception ex) { Console.Error.WriteLine("[LanCrew] recovery category=working-slot stage=drain type=" + ex.GetType().Name); }
            }
            if (ReferenceEquals(lease, _slot) && !LanSession.Active && Scope == scope && lease.WorkingPath == SaveLibrary.WorkingPath) lease.Restore();
        }
        catch (Exception ex) { GD.PushError("[LanCrew] recovery category=working-slot stage=restore type=" + ex.GetType().Name); }
        finally
        {
            if (ReferenceEquals(returning,drain)) returning = null;
            if (ReferenceEquals(lease, _slot) && !LanSession.Active && !lease.Exists) _slot = null;
        }
    }
    public static void RequireIdle()
    {
        if (QuickReload.Busy || LanSession.Active || RunManager.Instance.IsInProgress ||
            SaveManager.Instance.CurrentRunSaveTask is { IsCompleted: false })
            throw new InvalidOperationException("请先退出当前对局并等待保存、读档或快速SL完成。");
    }
    public static void ValidateEnvironment(RunEntry entry)
    {
        ModSyncInventory.RequireReady();
        if (entry.GameVersion != GameBuild.Version) throw new InvalidOperationException("请使用此存档对应的游戏版本。");
        if (!ModSyncInventory.MatchesSave(entry))
            throw new InvalidOperationException("存档所需模组与本次加载不同，请先恢复对应模组。");
    }
    public static void RemoveWorking(RunCatalog catalog, string path, string confirmedSource)
    {
        if (Path.GetFileName(path) != RunSaveManager.multiplayerRunSaveFileName) return;
        // Retirement by source key cannot authorize disposal of a leased working file.
        if (_slot?.Exists == true) return;
        foreach (var file in new[] { path, path + ".backup" })
        {
            if (!File.Exists(file)) continue;
            var bytes = File.ReadAllBytes(file); var run = SaveLibrary.Decode(bytes);
            // A tombstone for some other adventure is never this operation's authority.
            if (confirmedSource.Length > 0 && Key(run) == confirmedSource &&
                catalog.IsRetired("", confirmedSource, Convert.ToHexString(SHA256.HashData(bytes)))) File.Delete(file);
        }
    }
    // A known relay can keep an adventure going after a vanilla end hook. Unknown extensions keep data.
    public static bool HasUnresolvedEnding()
    {
        try
        {
            var type = AccessTools.TypeByName("Sts2ModCompatibility.Mod.RelayCoordinator");
            // The known relay gates WinRun before OnEnded. Confirm its ledger has no remaining leg.
            var active = type == null ? false : AccessTools.Property(type, "Active")?.GetValue(null);
            if (active is not bool) return true;
            if (active is true)
            {
                var adapter = AccessTools.TypeByName("Sts2ModCompatibility.Mod.RelayLedgerAdapter");
                var relay = AccessTools.TypeByName("Sts2ModCompatibility.Core.ActRelay");
                var state = RunManager.Instance.DebugOnlyGetState();
                if (adapter == null || relay == null || state == null) return true;
                var ledger = AccessTools.Method(adapter, "Read").Invoke(null, [state]);
                if (ledger != null && AccessTools.Property(ledger.GetType(), "Started")?.GetValue(ledger) is true &&
                    (AccessTools.Property(ledger.GetType(), "BridgePending")?.GetValue(ledger) is true ||
                     AccessTools.Method(relay, "Next").Invoke(null, [ledger]) != null)) return true;
            }
        }
        catch (Exception) { return true; }
        var patches = Harmony.GetPatchInfo(AccessTools.Method(typeof(RunManager), nameof(RunManager.OnEnded)));
        // A foreign ending hook has no declared finality contract. Do not guess that its original call was the final ending.
        return patches != null && patches.Owners.Any(owner => owner != LanCrew.Plugin.Owner);
    }
    public static void Complete(SerializableRun run, bool solo, bool explicitEnd = false, string reason = "ended")
    {
        if (solo || run.Players.Count == 1) return;
        if (!LanCrew.Plugin.BeforeComplete(run, solo, explicitEnd, reason)) return;
        if (!explicitEnd && !RunStateTrust.Trusted)
        {
            GD.PushWarning("[STS2 LAN Co-op] 本局已失步，结束通知不清理最近有效续玩归档；恢复或手动管理后再处理。");
            return;
        }
        if (!explicitEnd && HasUnresolvedEnding()) { GD.PushWarning("[STS2 LAN Co-op] 扩展接力结局未确认，保留续玩存档。"); return; }
        var catalog = SaveLibrary.Catalog;
        var key = Key(run);
        var matching = LanCrew.Plugin.CompletionEntries(catalog, run, solo, explicitEnd, reason).Where(i => i.Entry != null && Matches(catalog, i.Entry, key)).Select(i => i.Entry!).ToArray();
        if (matching.Length == 0 && !catalog.IsRetired("", key))
            catalog.Retire(Guid.NewGuid().ToString("N"), null, reason, key);
        foreach (var entry in matching) catalog.Retire(entry.Id, entry.Revision, reason, key);
        // Retire handles only each confirmed matching ID; unrelated tombstones are not cleanup authority.
        RemoveWorking(catalog, PathFor(true), key);
        SaveLibrary.Ended();
    }
    private static bool Matches(RunCatalog catalog, RunEntry entry, string key)
    {
        var branch = false;
        if (!LanCrew.Plugin.MatchBranch(entry,key,ref branch)) return branch;
        if (entry.SourceKey.Length > 0) return entry.SourceKey == key;
        try { return Key(SaveLibrary.Decode(catalog.ReadPayload(entry))) == key; }
        catch (Exception ex)
        {
            GD.PushWarning("[STS2 LAN Co-op] 旧归档无法确认来源，保留此条目：" + entry.Id + "，" + ex.Message);
            return false;
        }
    }
}

[HarmonyPatch]
internal static class TrackNativeWorkingWrites
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods() => new[]
    {
        AccessTools.Method(typeof(GodotFileIo), nameof(GodotFileIo.WriteFile), [typeof(string), typeof(byte[])]),
        AccessTools.Method(typeof(GodotFileIo), nameof(GodotFileIo.WriteFileAsync), [typeof(string), typeof(byte[])])
    };
    [HarmonyPriority(Priority.Last)]
    private static void Prefix(GodotFileIo __instance, string path, byte[] bytes) => RunStorage.ObserveNativeWrite(__instance, path, bytes);
}

[HarmonyPatch(typeof(GodotFileIo), nameof(GodotFileIo.RenameFile))]
internal static class GuardNativeRotation
{
    [HarmonyPriority(Priority.Last)]
    private static bool Prefix(GodotFileIo __instance, string sourcePath, string destinationPath) =>
        RunStorage.Rename(__instance, sourcePath, destinationPath);
}

[HarmonyPatch(typeof(RunManager), nameof(RunManager.OnEnded))]
internal static class RetireFinishedRun
{
    private static void Prefix(RunManager __instance, out bool __state) => __state = LanSession.Active && __instance.NetService?.Type != NetGameType.Singleplayer && __instance.ShouldSave &&
        AccessTools.Field(typeof(RunManager), "_runHistoryWasUploaded").GetValue(__instance) is not true &&
        __instance.DebugOnlyGetState()?.GameMode == GameMode.Standard;
    private static void Postfix(RunManager __instance, bool isVictory, bool __state, bool __runOriginal, object? __result)
    {
        if (!__state || !__runOriginal || __result == null) return;
        var run = __result as SerializableRun ?? AccessTools.Field(__result.GetType(), "run")?.GetValue(__result) as SerializableRun;
        if (run == null || run.Players.Count == 1 || !LanSession.Active) return;
        if (!isVictory && !__instance.IsAbandoned)
        {
            if (__instance.DebugOnlyGetState()?.Players.All(p => p.Creature.IsDead) != true) return;
            if (LanSession.HostedService != null) SaveLibrary.FreezeEnding();
            RunEndFlow.Begin(run);
            return;
        }
        if (LanSession.HostedService == null) return;
        if (!__instance.IsAbandoned && RunStorage.HasUnresolvedEnding())
        {
            // A foreign hook is a veto on retirement, not evidence of either outcome.
            _ = LanCrew.Plugin.GuardedVictory(run);
            return;
        }
        // Do not freeze a pending native write out of its own verification context.
        // When the host has already begun teardown, rely on verified history instead.
        if (__instance.IsAbandoned && SaveManager.Instance.CurrentRunSaveTask is {IsCompleted:false}) return;
        SaveLibrary.FreezeEnding();
        _ = CompleteEnded(run, __instance.IsAbandoned ? "abandoned" : "victory");
    }
    private static async Task CompleteEnded(SerializableRun run, string reason)
    {
        try
        {
            // Persist retirement before yielding or disconnecting. A late writer checks this tombstone.
            RunStorage.Complete(run, false, explicitEnd: true, reason: reason);
            if (SaveManager.Instance.CurrentRunSaveTask is { } pending)
            {
                try { await pending; }
                catch (Exception) { GD.PushWarning("[STS2 LAN Co-op] 结束时保存失败，仍清理已确认终局。"); }
            }
        }
        catch (Exception)
        {
            GD.PushError("[STS2 LAN Co-op] 已结算，清理待重试。");
            NativeUi.Notice(((SceneTree)Engine.GetMainLoop()).Root, "存档清理待重试", LanCrew.Plugin.CleanupNotice);
        }
    }
}
