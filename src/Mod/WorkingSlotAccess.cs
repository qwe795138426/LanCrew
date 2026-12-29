using System.Security.Cryptography;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Platform;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Borrowing a native slot never imports it or grants the bytes a mod environment.
internal static class WorkingSlotAccess
{
    private static bool pending;
    private static bool Available(Control menu) => GodotObject.IsInstanceValid(menu) && menu.IsVisibleInTree() && !menu.IsQueuedForDeletion();

    internal static async Task<(byte[] Bytes, string Source)?> Acquire(Control menu, RunEntry? target = null, CancellationToken stop = default)
    {
        if (pending) throw new InvalidOperationException("请先完成当前工作档确认。");
        pending = true;
        try
        {
            var scope = RunStorage.Scope;
            var owner = LanSession.Settings.PlayerId;
            var catalog = SaveLibrary.Catalog;
            void Check()
            {
                stop.ThrowIfCancellationRequested();
                LanCrew.Plugin.ReloadRecoveryCheck.Value?.Invoke();
                RunStorage.RequireIdle();
                if (!Available(menu) || scope != RunStorage.Scope || catalog.RootPath != SaveLibrary.Catalog.RootPath || owner != LanSession.Settings.PlayerId)
                    throw new OperationCanceledException("菜单、配置档或玩家身份已变化，未切换对局。");
            }
            Check();
            // Cancel this opener's wait, not the inventory scan shared with other pages.
            await ModSyncInventory.EnsureFresh().WaitAsync(stop);
            Check();
            var environment = ModSyncInventory.LastEnvironment;
            (byte[] Bytes, string Source)? selected = target == null ? null : SaveLibrary.ValidateTarget(target);
            var lease = RunStorage.Lease;
            if (lease.Exists) lease.Restore();
            WorkingSaveLease.Snapshot slot;
            try { slot = lease.Inspect(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new IOException("无法读取多人主档或备份，已停止切换。请检查文件和权限。", ex); }
            var reasons = Inspect(slot, catalog);
            if (reasons.Count != 0)
            {
                var message = string.Join("\n", reasons) +
                    "\n本次只借用工作槽。先核验并保存原主档和备份，离开房间时恢复。遇到冲突会保留双方。" +
                    "\n不会导入或续玩这些文件。要继续旧档，请恢复对应存档库及模组。取消将留在当前页面。";
                if (!await NativeUi.Confirm(menu, "保留原多人工作档？", message, "保留并继续", "LanWorkingSlot"))
                    throw new OperationCanceledException("已取消，原多人工作档和备份未改动。");
            }
            Check();
            ModSyncInventory.RequireReady();
            if (environment != ModSyncInventory.LastEnvironment) throw new IOException("模组环境已变化，请重新检查后再试。");
            if (target != null && reasons.Count != 0) selected = SaveLibrary.ValidateTarget(target);
            stop.ThrowIfCancellationRequested();
            RunStorage.AcquireLanSlot(slot);
            return selected;
        }
        finally { pending = false; }
    }

    private static List<string> Inspect(WorkingSaveLease.Snapshot slot, RunCatalog catalog)
    {
        RunEntry[]? entries = null;
        var reasons = new List<string>();
        foreach (var (name, bytes) in new[] { ("主档", slot.Main), ("备份", slot.Backup) })
        {
            if (bytes == null) continue;
            try
            {
                var run = SaveLibrary.Decode(bytes);
                if (run.PlatformType == PlatformType.Steam) continue;
                if (run.PlatformType != PlatformType.None || run.Players.Count is < 2 or > 4)
                    throw new InvalidDataException($"多人{name}格式无法识别，未借用工作槽。");
                var key = RunStorage.Key(run);
                var hash = Convert.ToHexString(SHA256.HashData(bytes));
                entries ??= LanCrew.Plugin.InspectCatalog(catalog).Select(i=>i.Entry).OfType<RunEntry>().ToArray();
                var exact = entries.Where(e=>e.PayloadHash == hash).ToArray();
                if (exact.Length == 0)
                    reasons.Add(name + (entries.Any(e=>LanCrew.Plugin.Source(e)==key) ? "与存档库修订不同。" : "缺少配套存档记录。"));
                else if (exact.Any(e=>e.GameVersion != GameBuild.Version || !ModSyncInventory.MatchesSave(e)))
                    reasons.Add(name + "的游戏版本或模组环境不符。");
                else if (exact.Any(e=>LanCrew.Plugin.Source(e)!=key || e.Owner != LanSession.Settings.PlayerId) || RunStateTrust.Keys.Contains(key))
                    reasons.Add(name + "的对局来源或主机身份无法确认。");
                else
                {
                    try { foreach (var entry in exact) catalog.VerifyCurrentPayload(entry); }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
                    { reasons.Add(name + "对应的存档库修订缺失或损坏。"); }
                }
            }
            catch (Exception ex) when (ex is JsonException or NullReferenceException or NotSupportedException)
            { throw new InvalidDataException($"多人{name}损坏或格式不受支持，请先备份检查。未借用工作槽。", ex); }
        }
        return reasons;
    }
}
