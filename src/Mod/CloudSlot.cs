using System.Reflection;
using System.Text;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

internal static partial class RunStorage
{
    private const string Main = RunSaveManager.multiplayerRunSaveFileName;
    private static bool SlotName(string path) => Path.GetFileName(path).Equals(Main, StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).Equals(Main + ".backup", StringComparison.OrdinalIgnoreCase);

    // Startup sync enumerates ALL profiles before the current profile is selected.
    // Locate the journal from the store's destination, even after process restart.
    internal static bool ProtectedSlot(ISaveStore store, string path)
    {
        if (!SlotName(path)) return false;
        var full = NativePath(store, path);
        var main = path.EndsWith(".backup", StringComparison.OrdinalIgnoreCase) ? full[..^7] : full;
        if (QueuedLanSave.Protects(main) || Writing.Value is {} write && SamePath(write.Path, main) ||
            _slot is {} slot && SamePath(slot.WorkingPath, main) && (slot.Exists || LanSession.Active)) return true;
        try { File.GetAttributes(JournalPath(ScopeFor(main))); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static readonly HashSet<string> Uploading = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    // The first upload is account-wide. After profile.save or progress has been
    // uploaded the next startup chooses download, which deletes local-only pairs.
    internal static Task? InterceptSync(CloudSaveStore store, string path, bool upload)
    {
        if (!SlotName(path)) return null;
        bool borrowed = ProtectedSlot(store, path);
        bool backup = path.EndsWith(".backup", StringComparison.OrdinalIgnoreCase);
        var file = NativePath(store, path);
        var main = backup ? file[..^7] : file;
        var lease = new WorkingSaveLease(JournalPath(ScopeFor(main)), main);
        try
        {
            if (borrowed)
            {
                if (!backup)
                {
                    // File.Exists also returns false on permission errors. Losing
                    // the probe is not evidence that this loan can return safely.
                    if (!lease.Exists)
                    {
                        if (upload) lease.BlockPlainReturn();
                    }
                    else if (lease.NeedsFirstUploadProbe(upload))
                    {
                        // Only startup probes the remote. A normal LAN save never does.
                        bool exists;
                        try { exists = store.CloudStore.FileExists(path); }
                        catch (Exception) { exists = false; } // preserve the intent on an unavailable backend
                        if (!exists) lease.DeferUpload();
                    }
                }
                return Task.CompletedTask;
            }
            if (lease.DeferredUpload() is not {} pending) return null;
            if (backup) return Task.CompletedTask; // backups are local-only
            lock (Uploading) if (!Uploading.Add(main)) return Task.CompletedTask;
            return ResumeUpload(store, path, lease, pending);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("[LanCrew] 无法核验待同步记录，已暂停多人档同步。类型：" + ex.GetType().Name);
            return Task.CompletedTask;
        }
    }

    private static async Task ResumeUpload(CloudSaveStore store, string path, WorkingSaveLease lease, WorkingSaveLease.Pair pending)
    {
        try
        {
            var local = RequireLocal(store);
            if (!SamePath(NativePath(local, path), lease.WorkingPath) || ProtectedSlot(store, path)) return;
            var snapshot = lease.Inspect();
            var observed = snapshot.Hashes;
            var remote = store.CloudStore;
            // Before any remote observation, persist verify-only, even if local
            // files have moved away or the backup changed. A remote observed now
            // may be deliberately deleted before the next synchronization.
            bool authorized = lease.ConsumeUpload(pending, observed);
            bool exists;
            try { exists = remote.FileExists(path); }
            catch
            {
                if (authorized) lease.CancelUnsubmittedProbe(pending, observed);
                throw;
            }
            if (!exists)
            {
                if (snapshot.Main == null && snapshot.Backup == null)
                {
                    // Vanilla deleted both originals. There is nothing to submit.
                    lease.FinishUpload(pending, observed, null);
                    return;
                }
                if (observed != pending)
                {
                    // No submission, no evidence of an intervening cloud version.
                    if (authorized) lease.CancelUnsubmittedProbe(pending, observed);
                    return;
                }
                if (!authorized || snapshot.Main == null) return;
                // Never re-arm after calling the writer, even when it throws.
                await remote.WriteFileAsync(path, snapshot.Main);
                if (!remote.FileExists(path)) throw new IOException("尚未确认云端主档，保留待同步记录。");
            }
            if (snapshot.Main == null) return;
            var stamp = remote.GetLastModifiedTime(path);
            if (remote.GetFileSize(path) != snapshot.Main.Length || await remote.ReadFileAsync(path) is not {} text ||
                !Encoding.UTF8.GetBytes(text).AsSpan().SequenceEqual(snapshot.Main) || remote.GetLastModifiedTime(path) != stamp)
                throw new IOException("云端与本地多人档不一致，已保留双方文件和待同步记录。请备份后核对。");
            lease.FinishUpload(pending, observed, stamp.UtcDateTime);
        }
        catch (Exception ex) { Console.Error.WriteLine("[LanCrew] 多人档尚未确认同步，保留本地记录。类型：" + ex.GetType().Name); }
        finally { lock (Uploading) Uploading.Remove(lease.WorkingPath); }
    }

    internal static GodotFileIo RequireLocal(ISaveStore store)
    {
        if (store is CloudSaveStore cloud && store.GetType() == typeof(CloudSaveStore)) store = cloud.LocalStore;
        if (store is GodotFileIo local && store.GetType() == typeof(GodotFileIo)) return local;
        throw new IOException("无法核验多人工作档的本地存储，已停止保存。");
    }

    // Decide *before* the first await. Never enter the cloud method (including
    // its timestamp update) and never replace the shared SaveManager store.
    internal static GodotFileIo? LocalWrite(CloudSaveStore cloud, string path)
    {
        if (!SlotName(path)) return null;
        if (Writing.Value is not {} write)
        {
            if (ProtectedSlot(cloud, path)) throw new IOException("借用中的多人工作档缺少写入授权。");
            return null;
        }
        var local = RequireLocal(cloud);
        if (!write.Current || !SamePath(NativePath(local, path), write.Path))
            throw new IOException("多人工作档写入目标或会话已变化。");
        return local; // GodotFileIo hooks recheck the ticket at observation and each rename.
    }
}

// SetUpSavedMultiplayer increments the count BEFORE installing the lobby service
// in RunManager. Only the exact save passed by this lobby may use its identity.
[HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpSavedMultiplayer))]
internal static class ReloadSource
{
    private static readonly AsyncLocal<LoadRunLobby?> Loading = new();
    private static void Prefix(LoadRunLobby lobby, out LoadRunLobby? __state)
    {
        __state = Loading.Value;
        Loading.Value = lobby;
    }
    private static void Finalizer(LoadRunLobby? __state) => Loading.Value = __state;
    internal static LoadRunLobby? For(object? save) => Loading.Value is {} lobby && ReferenceEquals(lobby.Run, save) ? lobby : null;
}

// SaveManager can queue behind a previous save before calling RunSaveManager.
// Carry the initiating session through that await, including disconnect/reborrow.
[HarmonyPatch]
internal static class QueuedLanSave
{
    private sealed record Origin(WorkingSaveLease? Slot, object? Host, string Session, ulong Epoch, LoadRunLobby? Lobby);
    private static readonly AsyncLocal<Origin?> Pending = new();
    private static IEnumerable<MethodBase> TargetMethods() => new[] {
        AccessTools.Method(typeof(SaveManager), nameof(SaveManager.SaveRun)),
        AccessTools.Method(typeof(SaveManager), nameof(SaveManager.IncrementNumReloads)) };
    internal static bool StaleHost(object? service) => EndingDeletion.Known(service) &&
        (!LanSession.Active || !ReferenceEquals(service, LanSession.HostedService));
    private static bool Prefix(object[] __args, ref Task __result, out Origin? __state)
    {
        __state = Pending.Value;
        // SaveRun(room, bool) follows the current game, even when a retired
        // LAN host remains installed. Do not report a successful save without
        // invoking the native solo writer. Reload counts carry an explicit type.
        if (__args[1] is NetGameType type ? type != NetGameType.Host : RunStorage.Solo) return true;
        // A disconnected service can still be installed on RunManager when a
        // callback first enters SaveManager, with no inherited async context.
        var lobby = ReloadSource.For(__args[0]);
        var service = lobby?.NetService ?? RunManager.Instance.NetService;
        if (StaleHost(service) || LanSession.Active && LanSession.HostedService != null &&
            !ReferenceEquals(service, LanSession.HostedService))
        {
            __result = Task.CompletedTask;
            return false;
        }
        if (__state == null && LanSession.Active)
            Pending.Value = new(RunStorage.Slot, service, AdmissionTransport.Session, QuickReload.Epoch, lobby);
        return true;
    }
    private static void Finalizer(Origin? __state) => Pending.Value = __state;
    internal static bool PendingSave => Pending.Value != null;
    internal static bool Protects(string main) => Pending.Value?.Slot is {} lease && RunStorage.SamePath(lease.WorkingPath, main);
    internal static void RequireCurrent()
    {
        if (Pending.Value is {} origin && (!LanSession.Active || origin.Slot == null || origin.Slot != RunStorage.Slot ||
            !ReferenceEquals(origin.Host, origin.Lobby?.NetService ?? RunManager.Instance.NetService) || !ReferenceEquals(origin.Host, LanSession.HostedService) ||
            origin.Session != AdmissionTransport.Session || origin.Epoch != QuickReload.Epoch))
            throw new IOException("等待保存期间 LAN 会话已变化，已取消多人写入。");
    }
}

[HarmonyPatch]
internal static class LocalCloudWrite
{
    private static IEnumerable<MethodBase> TargetMethods() => AccessTools.GetDeclaredMethods(typeof(CloudSaveStore))
        .Where(m => m.Name == nameof(CloudSaveStore.WriteFile));
    private static bool Prefix(CloudSaveStore __instance, string __0, object __1)
    {
        if (RunStorage.LocalWrite(__instance, __0) is not {} local) return true;
        if (__1 is byte[] bytes) local.WriteFile(__0, bytes);
        else local.WriteFile(__0, (string)__1);
        return false;
    }
}

[HarmonyPatch]
internal static class LocalCloudWriteAsync
{
    private static IEnumerable<MethodBase> TargetMethods() => AccessTools.GetDeclaredMethods(typeof(CloudSaveStore))
        .Where(m => m.Name == nameof(CloudSaveStore.WriteFileAsync));
    private static bool Prefix(CloudSaveStore __instance, string __0, object __1, ref Task __result)
    {
        if (RunStorage.LocalWrite(__instance, __0) is not {} local) return true;
        __result = __1 is byte[] bytes ? local.WriteFileAsync(__0, bytes) : local.WriteFileAsync(__0, (string)__1);
        return false;
    }
}

[HarmonyPatch]
internal static class DeferSlotSync
{
    private static IEnumerable<MethodBase> TargetMethods() => new[] {
        AccessTools.Method(typeof(CloudSaveStore), nameof(CloudSaveStore.SyncCloudToLocal)),
        AccessTools.Method(typeof(CloudSaveStore), nameof(CloudSaveStore.OverwriteCloudWithLocal)) };
    private static bool Prefix(CloudSaveStore __instance, string path, MethodBase __originalMethod, ref Task __result)
    {
        if (RunStorage.InterceptSync(__instance, path, __originalMethod.Name == nameof(CloudSaveStore.OverwriteCloudWithLocal)) is not {} task) return true;
        __result = task;
        return false;
    }
}

[HarmonyPatch]
internal static class GuardCloudFiles
{
    private static IEnumerable<MethodBase> TargetMethods() => new[] {
        AccessTools.Method(typeof(CloudSaveStore), nameof(CloudSaveStore.DeleteFile)),
        AccessTools.Method(typeof(CloudSaveStore), nameof(CloudSaveStore.ForgetFile)),
        AccessTools.Method(typeof(CloudSaveStore), nameof(CloudSaveStore.RenameFile)) };
    private static bool Prefix(CloudSaveStore __instance, object[] __args) =>
        !__args.Any(arg => RunStorage.ProtectedSlot(__instance, (string)arg));
}
