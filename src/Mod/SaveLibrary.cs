using System.Security.Cryptography;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Models;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

internal static class SaveLibrary
{
    internal static readonly CheckpointReadAhead Ahead=new();
    private static int writes;
    private static long writeVersion;
    internal static long WriteVersion=>Interlocked.Read(ref writeVersion);
    internal static bool Writing=>Volatile.Read(ref writes)!=0;
    internal static void BeginCapture()
    {
        Interlocked.Increment(ref writes);
        Interlocked.Increment(ref writeVersion);
        Ahead.Clear();
    }
    internal static void EndCapture()=>Interlocked.Decrement(ref writes);
    private static IdleWorkGate idleWarm;
    private static long nextWarmCheck;
    private static string? warmRoom;
    internal static void WarmIdle()
    {
        var now=System.Environment.TickCount64;
        var room=AdmissionTransport.Session;
        if(room==warmRoom && now<nextWarmCheck && now>=nextWarmCheck-1000)return;
        warmRoom=room;nextWarmCheck=now+1000;
        // Keep invalidation/safety checks at the original 1s cadence. Only the
        // optional start attempt below may wait; a room change checks at once.
        if(string.IsNullOrEmpty(room) || !LanSession.Active || LanSession.HostedService==null || _ending || _ended || LastError!=null ||
           !RunStateTrust.Trusted || Writing || ActiveEntry is not {} entry || _reloadPin!=null ||
           SaveManager.Instance.CurrentRunSaveTask is {IsCompletedSuccessfully:false}) { Ahead.Clear();idleWarm=default;return; }
        if(!idleWarm.Due(room,now,FrameWork.Deferred(room,now)))return;
        try { _=Ahead.Warm(Catalog,entry,room,ArchiveGeneration,WriteVersion); }
        catch(Exception) { Ahead.Clear(); }
    }
    public static RunEntry? ActiveEntry { get; private set; }
    private static string? _newId;
    internal static string Adventure => ActiveEntry?.Id ?? _newId ?? "";
    private static string _newName = "";
    public static Exception? LastError { get; private set; }
    private static RunEntry? _reloadPin;
    private static (RunEntry Summary, byte[] Bytes)? _reloadWrite;
    private static string? _selectedSource;
    public static long ArchiveGeneration { get; private set; }
    private static bool _ended;
    private static bool _ending;
    // Stop late native/extension saves from replacing the last playable checkpoint at game over.
    public static void FreezeEnding() { _ending = true; ArchiveGeneration++; }
    public static void HoldForReload(RunEntry entry)
    {
        if (_reloadPin != null || ActiveEntry is not {} active || !RunCatalog.SameRevision(active,entry)) throw new InvalidOperationException("保存点已变化，请重新发起SL。");
        _reloadPin = entry; _reloadWrite = null;
        ArchiveGeneration++;
    }
    private static readonly object PublicationKey=new();
    private sealed record PublicationDiagnostic(string Stage,string Reason,string Type);
    internal static (string Stage,string Reason,string Type)? PublicationRefusal(Exception failure)
    {
        try { return failure.Data[PublicationKey] is PublicationDiagnostic d ? (d.Stage,d.Reason,d.Type) : null; }
        catch (Exception) { return null; }
    }
    internal static async Task PublishReload(CancellationToken stop, Action requireLive, Action<RunEntry>? published = null)
    {
        var stage="prepare";var reason="pin";
        IOException Changed(string code)
        {
            reason=code;
            return new IOException("重载期间保存点已改变，未提交。");
        }
        try
        {
            var pin=_reloadPin ?? throw new IOException("固定保存点已释放。");
            var version=WriteVersion;
            reason="writing";
            if(Writing)throw new IOException("多人存档仍在写入，未提交重载。");
            reason="catalog";
            var catalog=Catalog;
            if (_reloadWrite is not {} written)
            {
                stage="complete";reason="no-write";
                FinishReload(true); published?.Invoke(pin); return;
            }
            var generation=ArchiveGeneration;
            var next=written.Summary with { Id=pin.Id, Name=pin.Name, Owner=pin.Owner };
            stage="stage";reason="cancel";
            var (staged,stamp)=await Task.Run(()=>
            {
                // Setup and loading may have taken several seconds since the commit barrier.
                // Do not supersede a damaged rollback point.
                reason="rollback-payload";
                catalog.VerifyCurrentPayload(pin);
                reason="cancel";
                stop.ThrowIfCancellationRequested();
                reason="revision";
                var revision=catalog.Stage(next,written.Bytes);
                reason="stamp";
                try { return (revision,catalog.StageStamp(revision)); }
                catch (Exception failure) { catalog.DiscardAfterFailure(revision,failure); throw; }
            },stop);
            try
            {
                stage="validate";reason="cancel";
                stop.ThrowIfCancellationRequested();
                // Cold evidence is not a mismatch. Finish the scan before rechecking
                // the entire publication fence; never yield inside that fence.
                if(ModSyncInventory.LastEnvironment.Length==0){
                    reason="environment";
                    await ModSyncInventory.EnsureReady().WaitAsync(TimeSpan.FromSeconds(8),stop);
                }
                reason="live";
                requireLive();
                if (Writing) throw Changed("writing");
                if (version!=WriteVersion) throw Changed("write-version");
                if (_reloadPin!=pin) throw Changed("pin");
                if (generation!=ArchiveGeneration) throw Changed("generation");
                if (_reloadWrite?.Bytes!=written.Bytes) throw Changed("buffer");
                if (LastError!=null) throw Changed("archive-error");
                if (ActiveEntry is not {} active || !RunCatalog.SameRevision(pin,active)) throw Changed("active");
                reason="native-task";
                if (SaveManager.Instance.CurrentRunSaveTask is {IsCompleted:false}) throw Changed(reason);
                reason="catalog-root";
                if (catalog.RootPath!=Catalog.RootPath) throw Changed(reason);
                reason="read-head";
                if (!RunCatalog.SameRevision(pin,catalog.Read(pin.Id))) throw Changed("disk-head");
                reason="environment";
                RunStorage.ValidateEnvironment(staged);
                reason="stamp";
                if (catalog.StageStamp(staged)!=stamp) throw new IOException("暂存的 SL 修订已变化，未提交。");
                reason="cancel";
                stop.ThrowIfCancellationRequested();
                stage="publish";reason="manifest";
                catalog.Publish(staged,pin);
            }
            catch (Exception failure) { await Task.Run(()=>catalog.DiscardAfterFailure(staged,failure)); throw; }
            stage="complete";reason="published";
            ActiveEntry=staged;
            LastError=null;
            FinishReload(true);
            published?.Invoke(staged);
            // Publication is final. Cleanup may fail or be deferred without aborting
            // the reload. This prune retains the old revision; subsequent native saves
            // may prune it, so QuickReload also keeps an independent favorited copy.
            try { await Task.Run(()=>catalog.Prune(staged,pin.Revision)); }
            catch (Exception ex) { Console.Error.WriteLine("[LanCrew] SL 已保存，旧修订清理留待下次保存。"+ex.GetType().Name); }
        }
        catch (Exception failure)
        {
            try
            {
                reason=RunCatalog.RefusalCode(failure) ?? reason;
                var type=failure switch {
                    TaskCanceledException=>"TaskCanceledException", OperationCanceledException=>"OperationCanceledException",
                    TimeoutException=>"TimeoutException", InvalidDataException=>"InvalidDataException",
                    FileNotFoundException=>"FileNotFoundException", DirectoryNotFoundException=>"DirectoryNotFoundException",
                    IOException=>"IOException", UnauthorizedAccessException=>"UnauthorizedAccessException",
                    InvalidOperationException=>"InvalidOperationException", JsonException=>"JsonException", _=>"Exception" };
                try { failure.Data[PublicationKey]=new PublicationDiagnostic(stage,reason,type); }
                catch (Exception) { /* Read-only exception data must not suppress the log. */ }
                Console.Error.WriteLine($"[LanCrew] SL publish stage={stage} reason={reason} type={type}");
            }
            catch (Exception) { /* Diagnostic failure must not replace the original exception. */ }
            throw;
        }
    }
    internal static void FinishReload(bool success)
    {
        if (_reloadPin == null) return;
        // On failure the existing manifest continues to refer to the validated recovery point.
        _reloadPin = null; _reloadWrite = null;
        if (success) _ending = false;
        ArchiveGeneration++;
    }
    public static async Task RestoreReloadPoint(byte[] bytes, RunEntry? recoveryPoint = null, RunEntry? published = null)
    {
        var generation = ArchiveGeneration;
        var host = LanSession.HostedService;
        var scope = RunStorage.Scope;
        var session = AdmissionTransport.Session;
        var epoch = QuickReload.Epoch;
        var lease = RunStorage.Slot;
        var held = _reloadPin;
        var pin = held ?? recoveryPoint;
        var expected = held ?? published;
        var catalog = Catalog;
        if (SaveManager.Instance.CurrentRunSaveTask is { } pending)
        { try { await pending; } catch (Exception ex) { GD.PushWarning("[STS2 LAN Co-op] 上次写入失败，尝试恢复固定保存点：" + ex.GetType().Name); } }
        // A disconnected host would bypass the multiplayer SaveRun hook entirely.
        if (!LanSession.Active || host == null || !ReferenceEquals(host, LanSession.HostedService) || scope != RunStorage.Scope ||
            session != AdmissionTransport.Session || epoch != QuickReload.Epoch || !ReferenceEquals(lease,RunStorage.Slot) ||
            generation != ArchiveGeneration || pin == null || held != _reloadPin || expected == null || ActiveEntry == null ||
            !RunCatalog.SameRevision(expected, ActiveEntry) || catalog.RootPath != Catalog.RootPath ||
            Convert.ToHexString(SHA256.HashData(bytes)) != pin.PayloadHash)
            throw new IOException("SL 会话或固定保存点已变化，已停止回写多人工作档，请从保留的恢复副本重新组队。");
        if (held == null)
        {
            // PublishReload releases the write pin, not the retained original revision.
            // Reopen it only under the same verified lease; ordinary native write checks
            // still validate each rotation, readback, owner, room and generation.
            if (RunStorage.Slot is not {} slot || slot.WorkingPath != WorkingPath || !slot.Exists || slot.HasConflict())
                throw new IOException("多人工作槽已变化，原修订和冲突恢复记录均保留。");
            RunStorage.ValidateEnvironment(pin);
            RequireSource(pin,Decode(bytes));
            catalog.RestoreReloadRevision(expected,pin);
            ActiveEntry=pin;
            HoldForReload(pin);
        }
        var manager = (RunSaveManager)AccessTools.Field(typeof(SaveManager), "_runSaveManager").GetValue(SaveManager.Instance)!;
        await manager.SaveRun(Decode(bytes, attachExtensions: true), true);
    }
    public static string WorkingPath => ProjectSettings.GlobalizePath(
        GameBuild.ScopedPath(Path.Combine(UserDataPathProvider.SavesDir, RunSaveManager.multiplayerRunSaveFileName)));
    public static RunCatalog Catalog
    {
        get
        {
            var profile = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetDirectoryName(WorkingPath)!)))[..16];
            return new RunCatalog(ProjectSettings.GlobalizePath("user://sts2_lan_coop/catalog/" + profile));
        }
    }
    public static async Task New(Control menu, string? name, CancellationToken stop=default)
    {
        var title = RunCatalog.ValidateName(string.IsNullOrWhiteSpace(name) ? $"多人冒险 {DateTime.Now:MM-dd HH:mm}" : name);
        await WorkingSlotAccess.Acquire(menu,stop:stop);
        _newId = Guid.NewGuid().ToString("N"); _selectedSource = null;
        _ended = false; _ending = false; ArchiveGeneration++;
        _newName = title;
        ActiveEntry = null; LastError = null;
    }
    public static async Task<byte[]> Select(Control menu, RunEntry entry, CancellationToken stop=default)
    {
        var selected = await WorkingSlotAccess.Acquire(menu, entry, stop) ?? throw new IOException("缺少已核验的目标存档。");
        _selectedSource = selected.Source;
        ActiveEntry = entry; _newId = null; LastError = null;
        _ended = false; _ending = false; ArchiveGeneration++;
        return selected.Bytes;
    }
    internal static (byte[] Bytes, string Source) ValidateTarget(RunEntry entry)
    {
        RunStorage.ValidateEnvironment(entry);
        if (entry.Kind != RunKind.Lan || entry.Owner != LanSession.Settings.PlayerId) throw new InvalidOperationException("此存档属于另一主机身份，不能更换主机角色。");
        var bytes = Catalog.ReadPayload(entry);
        var run = Decode(bytes);
        ValidateRun(run);
        if (run.Players.Count != entry.PlayerCount || !run.Players.Select(p => p.NetId).Order().SequenceEqual(entry.Slots.Select(s => s.NativeId).Order()))
            throw new InvalidDataException("存档索引与实际角色不一致，未加载。");
        var source = RunStorage.Key(run);
        if (entry.SourceKey.Length > 0 && LanCrew.Plugin.Source(entry) != source)
            throw new InvalidDataException("存档索引与实际对局来源不一致，未加载。");
        return (bytes, source);
    }
    public static SerializableRun Decode(byte[] bytes, bool attachExtensions = false)
    {
        var save = JsonSerializer.Deserialize(bytes, JsonSerializationUtility.GetTypeInfo<SerializableRun>())
            ?? throw new InvalidDataException("多人存档为空。");
        if (attachExtensions)
        {
            if (LanSession.Active) NeuvilletteRunInterop.ValidateSave(bytes);
            RunSaveExtensions.Attach(save, bytes);
        }
        return save;
    }

    public static RunEntry? ImportWorking()
    {
        var path = File.Exists(WorkingPath) ? WorkingPath : WorkingPath + ".backup";
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var catalog=Catalog;
        var entries=LanCrew.Plugin.InspectCatalog(catalog).Select(i=>i.Entry).OfType<RunEntry>().ToArray();
        var run = Decode(bytes);
        if (run.PlatformType != PlatformType.None) return null; // Native Steam is owned by the working-slot bridge.
        ValidateRun(run);
        var key=RunStorage.Key(run);
        if (RunStateTrust.Keys.Contains(key) || catalog.IsRetired("",key,hash)) return null;
        var exact=entries.Where(e=>e.PayloadHash==hash).ToArray();
        foreach (var candidate in exact) RunStorage.ValidateEnvironment(candidate);
        if (exact.Length>0) return Existing(catalog,exact[0]);
        var older = entries.FirstOrDefault(e => e.SourceKey == key);
        // A source key identifies the run, never the environment of different bytes.
        // Only return the already archived revision. Preserve the working files in the lease.
        if (older != null) return Existing(catalog,older);
        ModSyncInventory.RequireReady();
        throw new IOException("多人工作档缺少可核验的原始模组清单。原文件已保留，请恢复原存档库和对应模组后重试。");
    }
    internal static RunEntry Existing(RunCatalog catalog, RunEntry entry)
    {
        RunStorage.ValidateEnvironment(entry);
        _ = catalog.ReadPayload(entry);
        return entry;
    }

    private static void ValidateRun(SerializableRun run)
    {
        if (run.PlatformType != PlatformType.None || run.GameMode != GameMode.Standard || run.Players.Count is < 2 or > 4 ||
            run.Players.Count(p => p.NetId == 1) != 1)
            throw new InvalidDataException("仅支持主机ID为1的普通LAN多人存档；已保留原文件。");
    }
    internal static RunEntry Summarize(SerializableRun run) => new()
    {
        SourceKey = RunStorage.Key(run), GameMode = run.GameMode.ToString(),
        GameVersion=GameBuild.Version,
        PlayerCount = run.Players.Count, Act = run.CurrentActIndex + 1,
        Floor = run.VisitedMapCoords.Count,
        Slots = run.Players.Select(p => new SlotSummary
        {
            NativeId = p.NetId, Character = p.CharacterId?.Entry ?? "未知角色", Hp = p.CurrentHp, MaxHp = p.MaxHp, Gold = p.Gold,
            CharacterTitle = ModelDb.GetById<CharacterModel>(p.CharacterId!).Title.GetFormattedText(), Titles = Titles(p),
            Relics = p.Relics.Select(SavedItemText).ToList(), Deck = p.Deck.Select(SavedItemText).ToList(),
            Potions = p.Potions.Select(SavedItemText).ToList()
        }).ToList()
    };
    private static Dictionary<string, string> Titles(SerializablePlayer player)
    {
        var titles = new Dictionary<string, string>();
        foreach (var relic in player.Relics) titles[SavedItemText(relic)] = ModelDb.GetById<RelicModel>(relic.Id!).Title.GetFormattedText();
        foreach (var potion in player.Potions) titles[SavedItemText(potion)] = ModelDb.GetById<PotionModel>(potion.Id!).Title.GetFormattedText();
        foreach (var card in player.Deck) titles[SavedItemText(card)] = ModelDb.GetById<CardModel>(card.Id!).TitleLocString.GetFormattedText() +
            (card.CurrentUpgradeLevel > 0 ? $" +{card.CurrentUpgradeLevel}" : "");
        return titles;
    }
    private static string SavedItemText(object item)
    {
        var type = item.GetType();
        var id = type.GetProperty("Id")?.GetValue(item) ?? type.GetProperty("CardId")?.GetValue(item);
        var upgrades = type.GetProperty("CurrentUpgradeLevel")?.GetValue(item);
        return (id?.ToString() ?? item.ToString() ?? "未知内容") + (upgrades is int level && level > 0 ? $" +{level}" : "");
    }
    private static bool MatchesNewRun(SerializableRun run)
    {
        var manager = RunManager.Instance;
        return ReferenceEquals(manager.NetService, LanSession.HostedService) &&
            manager.DebugOnlyGetState() is {} state && state.GameMode == run.GameMode &&
            AccessTools.Field(typeof(RunManager), "_startTime").GetValue(manager) is long start && start == run.StartTime &&
            state.Rng.ToSerializable().Seed == run.SerializableRng.Seed &&
            state.Players.OrderBy(p=>p.NetId).Select(p=>(p.NetId,p.Character.Id.ToString())).SequenceEqual(
                run.Players.OrderBy(p=>p.NetId).Select(p=>(p.NetId,p.CharacterId?.ToString() ?? "")));
    }
    internal static void RequireSource(RunEntry source, SerializableRun run)
    {
        ValidateRun(run);
        if (source.Owner != LanSession.Settings.PlayerId || source.Kind != RunKind.Lan ||
            (source.SourceKey.Length == 0 ? _selectedSource : LanCrew.Plugin.Source(source)) != RunStorage.Key(run) ||
            source.PlayerCount != run.Players.Count || !source.Slots.Select(s=>s.NativeId).Order().SequenceEqual(run.Players.Select(p=>p.NetId).Order()))
            throw new InvalidDataException("多人工作档与本局来源或角色不一致，已保留原件和现场文件。");
    }
    internal static void RequireReloadCount(SerializableRun save, int previous)
    {
        if (save.NumReloads != checked(previous + 1) || _reloadWrite is not {} written ||
            Decode(written.Bytes).NumReloads != save.NumReloads)
            throw new IOException("原生重载计数未写入已核验的多人保存点，重试已停止。");
    }
    internal static void RequireWritable(string source)
    {
        if (_ended || _ending && _reloadPin == null) throw new IOException("结算期间已冻结工作档，请先完成全员重试确认。");
        if (_ending) QuickReload.RequireEndingWrite(_reloadPin!, source);
    }
    internal static void Capture(RunStorage.NativeWrite write, byte[] bytes, string hash)
    {
        if (!write.Current || _ended || _ending && _reloadPin == null) return;
        using var work=FrameWork.Measure(FrameWork.Kind.Archive);
        var reread = Decode(bytes);
        ValidateRun(reread);
        var key = RunStorage.Key(reread);
        var source = _reloadPin ?? ActiveEntry;
        if (source != null) RequireSource(source, reread);
        if (key != write.Source || reread.SaveTime != write.SaveTime || !write.SameCount(reread) ||
            _reloadPin != null && (ActiveEntry == null || !RunCatalog.SameRevision(_reloadPin, ActiveEntry)) ||
            source == null && (_newId == null || !MatchesNewRun(reread)))
            throw new InvalidDataException("多人工作档与本次写入、对局来源或角色不一致，未授权恢复，已保留原件和现场文件。");
        if (!RunStateTrust.Trusted && _reloadPin == null)
        {
            RunStateTrust.Protect(reread);
            return;
        }
        var summary = ModSyncInventory.Saves.Stamp(Summarize(reread), source);
        // Even if manifest publication fails, this exact native write now has verified ownership.
        write.Authorize(hash);
        if (write.Returning) return; // Verify the final working bytes without publishing into a closed room.
        if (_reloadPin != null) { _reloadWrite = (summary, bytes); return; }
        var current = ActiveEntry;
        ActiveEntry = Catalog.CommitFrom(summary with
        {
            Id = current?.Id ?? _newId ?? Guid.NewGuid().ToString("N"),
            Name = current?.Name ?? (string.IsNullOrEmpty(_newName) ? $"多人冒险 {DateTime.Now:MM-dd HH:mm}" : _newName),
            Owner = current?.Owner ?? LanSession.Settings.PlayerId
        }, bytes, current);
        _newId = null; LastError = null;
        Catalog.Prune(ActiveEntry);
    }
    public static void Rename(string id, string name)
    {
        var entry = Catalog.Rename(id, name);
        if (ActiveEntry?.Id == id) ActiveEntry = entry;
    }
    public static async Task<VerifiedSave> EnsureSaved(bool frozenCheckpoint = false, CancellationToken stop = default)
    {
        var generation = ArchiveGeneration;
        if (frozenCheckpoint && !_ending) throw new InvalidOperationException("没有已固定的失败保存点。");
        if (SaveManager.Instance.CurrentRunSaveTask is { } pending)
        {
            try { await pending; }
            catch (Exception ex)
            {
                if (!frozenCheckpoint) throw;
                GD.PushWarning("[STS2 LAN Co-op] 结束时写入失败，复核已固定的有效保存点：" + ex.Message);
            }
        }
        if (!frozenCheckpoint && LastError != null) throw new IOException("上次存档归档失败，尚未安全保存，已保留当前游戏。", LastError);
        var entry = ActiveEntry ?? throw new InvalidOperationException("尚无原版有效保存点，请稍后重试保存退出。");
        if(Writing)throw new IOException("多人存档仍在写入，请稍后重试。");
        var version=WriteVersion;
        var room=AdmissionTransport.Session;
        var catalog = Catalog;
        await ModSyncInventory.EnsureReady();
        stop.ThrowIfCancellationRequested();
        var point = frozenCheckpoint || !RunStateTrust.Trusted
            ? await VerifiedSave.Read(catalog,entry,generation,stop)
            : await Ahead.Read(catalog,entry,room,generation,version,stop);
        if(version!=WriteVersion || room!=AdmissionTransport.Session)throw new IOException("预读期间存档或会话已变化，请重试。");
        CheckPoint(point,stop,frozenCheckpoint);
        if (frozenCheckpoint) LastError = null;
        return point;
    }
    internal static void CheckPoint(VerifiedSave point, CancellationToken stop, bool frozen = false)
    {
        point.RequireCurrent(Catalog,ActiveEntry,ArchiveGeneration,stop);
        if (Writing || point.WriteVersion!=WriteVersion || SaveManager.Instance.CurrentRunSaveTask is { IsCompleted:false } || !frozen && LastError!=null)
            throw new IOException("存档正在更新或归档失败，请稍后重试。");
        RunStorage.ValidateEnvironment(point.Entry);
    }
    public static void Failed(Exception ex) { LastError = ex;FrameWork.Failed(FrameWork.Kind.Archive); }
    public static void Ended() { _ended = true; ActiveEntry = null; _newId = null; ArchiveGeneration++; }
    public static void Delete(string id, string? revision)
    {
        RunStorage.RequireIdle(); Catalog.Retire(id, revision, "deleted");
        // Deleting a catalog entry does not grant authority over a native slot with the same source.
        if (ActiveEntry?.Id == id) ActiveEntry = null;
        ArchiveGeneration++;
    }
}

[HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), [typeof(SerializableRun), typeof(bool)])]
internal static class ArchiveNativeSavePatch
{
    private static void Prefix(SerializableRun save, bool isMultiplayer, ISaveStore ____saveStore,
        IProfileIdProvider ____profileIdProvider, out RunStorage.NativeWrite? __state)
    {
        __state = null;
        if (!isMultiplayer) return;
        if (LanSession.Active || QueuedLanSave.StaleHost(RunManager.Instance.NetService))
        {
            // Standalone native managers can target another profile. The shared
            // game manager must still match the original lease after a switch.
            if (____profileIdProvider is not SaveManager && ____profileIdProvider.CurrentProfileId != SaveManager.Instance.CurrentProfileId &&
                !QueuedLanSave.PendingSave) return;
            if (QueuedLanSave.StaleHost(ReloadSource.For(save)?.NetService ?? RunManager.Instance.NetService))
                throw new IOException("原 LAN 房主已离房，已停止多人保存。");
            if (LanSession.Active) RunStorage.RequireLocal(____saveStore);
        }
        __state = RunStorage.TrackNativeSave(save, isMultiplayer);
    }
    private static void Finalizer(RunStorage.NativeWrite? __state) { if (__state != null) RunStorage.EndNativeSave(__state); }
    // Wrap the completed extension chain, so the archive includes append-only save metadata.
    [HarmonyPriority(Priority.Last)]
    private static void Postfix(RunStorage.NativeWrite? __state, ref Task __result)
    {
        if (__state != null)
            __result = Capture(__result, __state);
    }
    private static async Task Capture(Task original, RunStorage.NativeWrite write)
    {
        SaveLibrary.BeginCapture();
        try
        {
            await original;
            if (!write.Current) return;
            var (bytes,hash) = await Task.Run(write.ReadBack);
            if (!write.Current) return;
            await ModSyncInventory.EnsureReady();
            if (write.Current) SaveLibrary.Capture(write, bytes, hash);
        }
        catch (Exception ex)
        {
            if (write.Current)
            {
                SaveLibrary.Failed(ex);
                GD.PushError(QuickReload.Busy ? "[LanCrew] SL archive failed: "+ex.GetType().Name : $"[LAN Crew] 多人保存归档失败，工作槽将按核验结果恢复：{ex}");
            }
            throw;
        }
        finally { SaveLibrary.EndCapture(); }
    }
}

[HarmonyPatch(typeof(NPauseMenu), "OnSaveAndQuitButtonPressed")]
internal static class SaveExitGuard
{
    private static bool _busy;
    internal static bool Busy => _busy;
    private static bool Prefix(NPauseMenu __instance)
    {
        if (RunStorage.Solo) return true;
        if (QuickReload.Busy) return false;
        if (!LanSession.Active || LanSession.HostedService == null) return true;
        // Never turn a partially acknowledged rebuild/restart into an ordinary Quit.
        if (LanCrew.Plugin.Deciding || RoomDeparture.Notifying) return false;
        if (RoomDeparture.OrdinaryExitWaitSeconds is var seconds && seconds>0)
        {
            NativeUi.Notice(__instance, "请稍后保存并退出", $"正在等待队友的重建/重开通知失效，请在 {seconds} 秒后再次保存并退出。");
            return false;
        }
        if (!_busy) _ = Guard(__instance);
        return false;
    }
    private static async Task Guard(NPauseMenu menu)
    {
        _busy = true;
        try
        {
            await SaveLibrary.EnsureSaved();
            if (!RunStateTrust.Trusted && !await NativeUi.Confirm(menu, "保留有效保存点并退出", "本局已发生状态失步。将保留最近有效归档，失步后的进度不会覆盖它。", "退出")) return;
            await NGameReturn();
        }
        catch (Exception ex)
        {
            GD.PushError($"[STS2 LAN Co-op] 保存并退出被阻止：{ex}");
            var dialog = new AcceptDialog { Title = "保存并退出未完成", DialogText = ex.Message };
            menu.AddChild(dialog); dialog.Confirmed += dialog.QueueFree; dialog.Canceled += dialog.QueueFree; dialog.PopupCentered();
        }
        finally { _busy = false; }
    }
    private static Task NGameReturn()
    {
        LanCrew.Plugin.ExitStart(out var marker);
        var task = MegaCrit.Sts2.Core.Nodes.NGame.Instance!.ReturnToMainMenu();
        LanCrew.Plugin.ExitResult(marker, ref task);
        return task;
    }
}
