using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sts2LanCoop.Core;

public enum RunKind { Lan, Solo }
public sealed record CatalogItem(string Id, RunEntry? Entry, string? Error);
public sealed record RetiredRun(string Id, string SourceKey, string Reason, string[] Hashes);

public sealed record SlotSummary
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public ulong NativeId { get; init; }
    public string Character { get; init; } = "";
    public string CharacterTitle { get; init; } = "";
    public Dictionary<string, string> Titles { get; init; } = [];
    public int Hp { get; init; }
    public int MaxHp { get; init; }
    public int Gold { get; init; }
    public List<string> Relics { get; init; } = [];
    public List<string> Deck { get; init; } = [];
    public List<string> Potions { get; init; } = [];
}

public sealed record RunEntry
{
    public int Schema { get; init; } = 2;
    [JsonIgnore] internal string? LegacyPayload { get; init; }
    [JsonIgnore] internal bool PreProfile => LegacyPayload is { Length: 64 } && LegacyPayload == PayloadHash &&
        Schema == 1 && Kind == RunKind.Lan && ModEnvironment == "" && ModProfile is { Count: 0 };
    public RunKind Kind { get; init; }
    public string SourceKey { get; init; } = "";
    public string GameMode { get; init; } = "Standard";
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public string Revision { get; init; } = "";
    public string PayloadHash { get; init; } = "";
    public string GameVersion { get; init; } = "v0.107.1";
    public string ModEnvironment { get; init; } = "";
    public List<SyncMod> ModProfile { get; init; } = [];
    public int PlayerCount { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public ulong Owner { get; init; }
    public int Act { get; init; }
    public int Floor { get; init; }
    public DateTimeOffset SavedAt { get; init; }
    public List<SlotSummary> Slots { get; init; } = [];
}

public sealed class RunCatalog(string root, RunKind kind = RunKind.Lan)
{
    public string RootPath => Path.GetFullPath(root);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static string ValidateName(string? name)
    {
        var value = name?.Trim().Normalize() ?? "";
        if (value.Length is 0 or > 40 || value.Any(char.IsControl)) throw new InvalidDataException("存档名称应为1–40个可见字符。");
        return value;
    }
    private static void ValidateId(string id)
    { if (id.Length != 32 || !id.All(char.IsAsciiHexDigit)) throw new InvalidDataException("存档标识无效。"); }
    private string RunDir(string id) { ValidateId(id); var path = Path.Combine(RootPath, id); CheckPlain(path); return path; }
    private void CheckPlain(string path)
    {
        var full = Path.GetFullPath(path);
        if (full != RootPath && !full.StartsWith(RootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("存档路径越界。");
        for (var dir = new DirectoryInfo(full); dir != null; dir = dir.Parent)
        {
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("存档路径包含链接，停止操作。");
            if (dir.FullName == RootPath) break;
        }
    }
    private void CheckTree(string path)
    {
        CheckPlain(path);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) throw new IOException("存档目录包含链接，停止清理。");
            if (Directory.Exists(entry)) CheckTree(entry);
        }
    }
    public IReadOnlyList<CatalogItem> Inspect()
    {
        if (!Directory.Exists(root)) return [];
        CheckPlain(root);
        return Directory.EnumerateDirectories(root).Where(d => Path.GetFileName(d).Length == 32 && Path.GetFileName(d).All(char.IsAsciiHexDigit))
            .Where(d => !IsRetired(Path.GetFileName(d), ""))
            .Select(d => { var id = Path.GetFileName(d); try { return new CatalogItem(id, Read(id), null); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or InvalidOperationException)
                { return new CatalogItem(id, null, ex.Message); } }).ToArray();
    }
    public IReadOnlyList<RunEntry> List() => !Directory.Exists(root) ? [] : Directory.EnumerateDirectories(root)
        .Where(d => Path.GetFileName(d).Length == 32 && Path.GetFileName(d).All(char.IsAsciiHexDigit))
        .Where(d => File.Exists(Path.Combine(d, "manifest.json")))
        .Where(d => !IsRetired(Path.GetFileName(d), ""))
        .Select(d => Read(Path.GetFileName(d))).OrderByDescending(e => e.SavedAt).ToArray();

    public RunEntry Read(string id)
    {
        ValidateId(id);
        if (IsRetired(id, "")) throw new InvalidOperationException("此标识存在退役记录，不能直接继续；现有目录材料不在浏览时清理，请使用安全修复引导核对。");
        var metadata = LanCrew.Plugin.ReadSyncJson(Path.Combine(RunDir(id), "manifest.json"));
        var entry = ParseMetadata(metadata);
        ValidateId(entry.Revision);
        if (entry.Id != id || entry.Schema is not (1 or 2) || entry.Kind != kind || !ValidPlayers(entry) ||
            entry.Slots.Count != entry.PlayerCount || entry.Slots.Select(s => s.NativeId).Distinct().Count() != entry.PlayerCount ||
            (entry.Schema == 1 && kind != RunKind.Lan))
            throw new InvalidDataException("存档索引、人数或主机角色无效，未改动原文件。");
        return entry;
    }

    // Manifests and floor summaries use the same evidence. Never infer provenance
    // from default values or accept a serialized flag as proof.
    internal static RunEntry ParseMetadata(byte[] metadata)
    {
        var entry = JsonSerializer.Deserialize<RunEntry>(metadata, Json)
            ?? throw new InvalidDataException("存档索引为空。");
        if (entry.Schema is not (1 or 2)) throw new InvalidDataException("存档索引版本无效。");
        if (entry.Schema != 1 || entry.Kind != RunKind.Lan) return entry;
        using var document = JsonDocument.Parse(metadata);
        foreach (var field in document.RootElement.EnumerateObject())
            if (field.Name.Equals(nameof(RunEntry.ModEnvironment), StringComparison.OrdinalIgnoreCase) ||
                field.Name.Equals(nameof(RunEntry.ModProfile), StringComparison.OrdinalIgnoreCase)) return entry;
        return entry with { LegacyPayload = entry.PayloadHash };
    }
    private static byte[] Metadata(RunEntry entry)
    {
        if (!entry.PreProfile) return JsonSerializer.SerializeToUtf8Bytes(entry, Json);
        var legacy = JsonSerializer.SerializeToNode(entry, Json)!.AsObject();
        legacy.Remove(nameof(RunEntry.ModEnvironment)); legacy.Remove(nameof(RunEntry.ModProfile));
        return JsonSerializer.SerializeToUtf8Bytes(legacy, Json);
    }

    private static void CheckPayloadSize(long length)
    {
        if (length is <= 0 or > 16 * 1024 * 1024) throw new InvalidDataException("存档载荷大小异常。");
    }
    private string CurrentPayloadPath(RunEntry entry)
    {
        var current = Read(entry.Id);
        if (current.Revision!=entry.Revision) throw new InvalidOperationException("存档已更新，请刷新列表。");
        if (!SameRevision(current,entry)) throw new IOException("存档索引已变化，请刷新列表。");
        var file = Path.Combine(RunDir(entry.Id), "revisions", entry.Revision, "native-run.save");
        CheckPayloadSize(new FileInfo(file).Length);
        return file;
    }
    public byte[] ReadPayload(RunEntry entry)
    {
        var payload = File.ReadAllBytes(CurrentPayloadPath(entry));
        if (Convert.ToHexString(SHA256.HashData(payload)) != entry.PayloadHash)
            throw new InvalidDataException("存档校验失败，未加载或覆盖。请保留文件以便恢复。");
        return payload;
    }

    // Recheck an already-owned checkpoint without materializing another full save.
    // Hash the disk bytes even on mismatch: corruption must still precede cancellation
    // and a changed in-memory checkpoint is a separate error at the caller.
    internal bool PayloadMatches(RunEntry entry, byte[] expected)
    {
        using var file = File.OpenRead(CurrentPayloadPath(entry));
        long length = file.Length;
        CheckPayloadSize(length); // The file may have changed since the path check.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        bool matches = length == expected.Length;
        Span<byte> buffer = stackalloc byte[16384];
        for (long offset = 0; offset < length; offset += buffer.Length)
        {
            var part = buffer[..(int)Math.Min(buffer.Length, length - offset)];
            file.ReadExactly(part);
            hash.AppendData(part);
            if (matches && !part.SequenceEqual(expected.AsSpan((int)offset, part.Length))) matches = false;
        }
        // A valid prefix with a new tail is a changed checkpoint, not a bad digest.
        if (file.ReadByte() != -1) matches = false;
        if (Convert.ToHexString(hash.GetHashAndReset()) != entry.PayloadHash)
            throw new InvalidDataException("存档校验失败，未加载或覆盖。请保留文件以便恢复。");
        return matches;
    }

    // The private read-ahead buffer replaces only the large allocation, never the
    // live disk check. Hash the buffer and compare every byte, even at equal mtime.
    internal void CheckReadAhead(RunEntry entry, byte[] bytes, CancellationToken stop)
    {
        using var file=File.OpenRead(CurrentPayloadPath(entry));
        if(file.Length!=bytes.Length || Convert.ToHexString(SHA256.HashData(bytes))!=entry.PayloadHash)
            throw new InvalidDataException("预读保存点校验失败，请重试。");
        Span<byte> chunk=stackalloc byte[16384];
        for(int offset=0;offset<bytes.Length;offset+=chunk.Length)
        {
            stop.ThrowIfCancellationRequested();
            var part=chunk[..Math.Min(chunk.Length,bytes.Length-offset)];
            file.ReadExactly(part);
            if(!part.SequenceEqual(bytes.AsSpan(offset,part.Length)))throw new InvalidDataException("保存点内容已变化，请重试。");
        }
        if(file.ReadByte()!=-1)throw new InvalidDataException("保存点长度已变化，请重试。");
    }

    // Verification-only reads do not need another save-sized managed buffer.
    private static void VerifyFile(string path,string expected)
    {
        using var input=File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(input))!=expected)
            throw new InvalidDataException("存档读回校验失败，已停止发布。");
    }
    internal void VerifyCurrentPayload(RunEntry entry) => VerifyFile(CurrentPayloadPath(entry),entry.PayloadHash);

    // SL rollback owns the entire published manifest, not just its revision identity.
    // Rename and other same-revision edits must survive a later final-barrier failure.
    private bool SameReloadPublication(RunEntry published) => SameRevision(Read(published.Id),published) &&
        File.ReadAllBytes(Path.Combine(RunDir(published.Id),"manifest.json")).AsSpan().SequenceEqual(Metadata(published));
    internal void RestoreReloadRevision(RunEntry published, RunEntry original)
    {
        using var writer = RunCatalogWriteGate.Enter(RootPath);
        if (published.Id!=original.Id || published.Owner!=original.Owner || published.SourceKey!=original.SourceKey ||
            published.Kind!=original.Kind || published.PlayerCount!=original.PlayerCount ||
            !published.Slots.Select(s=>s.NativeId).SequenceEqual(original.Slots.Select(s=>s.NativeId)) ||
            !SameReloadPublication(published))
            throw new IOException("SL 归档已变化，未覆盖当前保存点。");
        ValidateId(original.Revision);
        var directory=Path.Combine(RunDir(original.Id),"revisions",original.Revision);
        CheckPlain(directory);
        var summary=ParseMetadata(LanCrew.Plugin.ReadSyncJson(Path.Combine(directory,"summary.json")));
        if(!SameRevision(summary,original))throw new IOException("SL 原修订索引已变化，未恢复。");
        var payload=Path.Combine(directory,"native-run.save");
        if(new FileInfo(payload).Length is <=0 or >16*1024*1024)throw new InvalidDataException("SL 原保存点大小异常。");
        VerifyFile(payload,original.PayloadHash);
        if(!SameReloadPublication(published))throw new IOException("SL 归档已变化，未覆盖当前保存点。");
        AtomicManifest(original,published,writer);
    }

    internal static bool SameRevision(RunEntry a, RunEntry b) => a.Id == b.Id && a.Revision == b.Revision &&
        a.PayloadHash == b.PayloadHash && a.Owner == b.Owner && a.SourceKey == b.SourceKey && a.Kind == b.Kind &&
        SameEnvironment(a,b) && a.PlayerCount == b.PlayerCount &&
        a.Slots.Select(s=>s.NativeId).SequenceEqual(b.Slots.Select(s=>s.NativeId));
    internal static bool SameEnvironment(RunEntry a, RunEntry b) =>
        a.GameVersion == b.GameVersion && a.ModEnvironment == b.ModEnvironment && a.PreProfile == b.PreProfile && a.Schema==b.Schema &&
        a.ModProfile!=null && b.ModProfile!=null && a.ModProfile.Count==b.ModProfile.Count &&
        a.ModProfile.Zip(b.ModProfile).All(pair=>SameMod(pair.First,pair.Second));
    private static bool SameMod(SyncMod a,SyncMod b) => a!=null && b!=null && a.Id==b.Id && a.Version==b.Version &&
        a.Loaded==b.Loaded && a.Gameplay==b.Gameplay && a.Fingerprint==b.Fingerprint && a.Unavailable==b.Unavailable &&
        a.Dependencies!=null && b.Dependencies!=null && a.Dependencies.SequenceEqual(b.Dependencies);

    // Compatibility writes (including copies and migrations) use the head seen
    // during staging. A live save instead supplies its own, earlier checkpoint.
    public RunEntry Commit(RunEntry proposed, byte[] payload)
    {
        var next = StageRevision(proposed,payload,out var previous,keepName:true);
        return CommitStaged(next,previous);
    }
    internal RunEntry CommitFrom(RunEntry proposed, byte[] payload, RunEntry? expected)
    {
        return CommitStaged(Stage(proposed,payload),expected);
    }
    private RunEntry CommitStaged(RunEntry next, RunEntry? expected)
    {
        try { Publish(next,expected); }
        catch (Exception failure) { DiscardAfterFailure(next,failure); throw; }
        return next;
    }
    internal RunEntry Stage(RunEntry proposed, byte[] payload) => StageRevision(proposed,payload,out _,keepName:false);
    private RunEntry StageRevision(RunEntry proposed, byte[] payload, out RunEntry? previous, bool keepName)
    {
        using var writer = RunCatalogWriteGate.Enter(RootPath);
        previous = null;
        LanCrew.Plugin.PreserveKey(this, ref proposed);
        ValidateId(proposed.Id);
        if (proposed.Kind != kind || IsRetired(proposed.Id, proposed.SourceKey)) throw new InvalidOperationException("此对局已删除或结束，拒绝迟到保存。");
        if (payload.Length is 0 or > 16 * 1024 * 1024) throw new InvalidDataException("存档载荷大小异常。");
        if (!ValidPlayers(proposed) || proposed.Slots.Count != proposed.PlayerCount ||
            proposed.Slots.Select(s => s.NativeId).Distinct().Count() != proposed.PlayerCount)
            throw new InvalidDataException("保存人数或主机角色不正确。");
        var hash = Convert.ToHexString(SHA256.HashData(payload));
        if (proposed.LegacyPayload != null && (!proposed.PreProfile || proposed.PayloadHash != hash))
            throw new InvalidDataException("旧档来源仅适用于原始修订，请先核验模组环境。");
        var directory = RunDir(proposed.Id);
        if (File.Exists(Path.Combine(directory, "manifest.json")))
        {
            previous = Read(proposed.Id);
            if (previous.Owner != proposed.Owner || previous.PlayerCount != proposed.PlayerCount ||
                !previous.Slots.Select(s => s.NativeId).Order().SequenceEqual(proposed.Slots.Select(s => s.NativeId).Order()))
                throw new InvalidDataException("已有存档的主机、人数和角色槽位不能改变。");
            if (previous.Schema == 1)
            {
                var backup = Path.Combine(directory, "manifest.schema1.backup");
                if (!File.Exists(backup)) File.Copy(Path.Combine(directory, "manifest.json"), backup);
            }
        }
        var revision = Guid.NewGuid().ToString("N");
        var copySchema = kind == RunKind.Lan && proposed.Schema == 1 && proposed.PayloadHash == hash ? 1 : 2;
        var name = ValidateName(proposed.Name);
        // A compatibility save based on an older snapshot is not a rename.
        if (keepName && kind == RunKind.Lan && previous != null) name = ValidateName(previous.Name);
        var next = proposed with { Schema = copySchema, Name = name, Revision = revision,
            PayloadHash = hash, SavedAt = DateTimeOffset.UtcNow };
        var revisions = Path.Combine(directory, "revisions");
        var temporary = Path.Combine(revisions, ".staging-" + revision);
        Directory.CreateDirectory(temporary);
        try
        {
            File.WriteAllBytes(Path.Combine(temporary, "native-run.save"), payload);
            File.WriteAllBytes(Path.Combine(temporary, "summary.json"), Metadata(next));
            VerifyFile(Path.Combine(temporary,"native-run.save"),next.PayloadHash);
            return next;
        }
        catch (Exception failure) { CleanupAfterFailure(failure,"LanCrew.DiscardStage",()=>DiscardStage(next)); throw; }
    }
    internal (long Size,DateTime Write,long SummarySize,DateTime SummaryWrite) StageStamp(RunEntry entry)
    {
        var directory=Path.Combine(RunDir(entry.Id),"revisions",".staging-"+entry.Revision);
        var payload=new FileInfo(Path.Combine(directory,"native-run.save"));
        var summary=new FileInfo(Path.Combine(directory,"summary.json"));
        return (payload.Length,payload.LastWriteTimeUtc,summary.Length,summary.LastWriteTimeUtc);
    }
    internal void Publish(RunEntry next, RunEntry? expected = null) => AtomicManifest(next,expected,null);
    // Busy or failed cleanup is secondary. Preserve the original exception (including
    // its cancellation token); leave this private stage in place rather than queue or sweep.
    private static void CleanupAfterFailure(Exception failure, string key, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception secondary) { if (!failure.Data.IsReadOnly) failure.Data[key] = secondary; }
    }
    internal void DiscardAfterFailure(RunEntry staged, Exception failure) =>
        CleanupAfterFailure(failure,"LanCrew.DiscardStage",()=>Discard(staged));
    internal void Discard(RunEntry staged)
    {
        using var writer = RunCatalogWriteGate.Enter(RootPath);
        DiscardStage(staged);
    }
    private void DiscardStage(RunEntry staged)
    {
        var temporary=Path.Combine(RunDir(staged.Id),"revisions",".staging-"+staged.Revision);
        if (!Directory.Exists(temporary)) return;
        CheckTree(temporary);
        Directory.Delete(temporary,true);
    }

    private bool ValidPlayers(RunEntry entry) => kind == RunKind.Solo ? entry.PlayerCount == 1 :
        entry.PlayerCount is >= 2 and <= 4 && entry.Slots.Count(s => s.NativeId == 1) == 1;

    private string RetiredPath => Path.Combine(RootPath, "retired");
    // One validator for browsing, late-save gates and destructive operations. Read every
    // record before matching: an early match must not hide a malformed sibling tombstone.
    private RetiredRun[] ReadRetired()
    {
        if (!Directory.Exists(RetiredPath)) return [];
        CheckPlain(RetiredPath);
        return Directory.EnumerateFiles(RetiredPath, "*.json").Select(file =>
        {
            var id = Path.GetFileNameWithoutExtension(file);
            ValidateId(id);
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("退役记录包含链接，原件保留；请使用安全修复引导核对。");
            var record = JsonSerializer.Deserialize<RetiredRun>(LanCrew.Plugin.ReadSyncJson(file), Json);
            if (record == null || record.Id != id || record.SourceKey == null || record.Reason == null ||
                record.Hashes == null || record.Hashes.Any(h => h == null || h.Length != 64 || !h.All(char.IsAsciiHexDigit)))
                throw new InvalidDataException("退役记录损坏，原件保留；请使用安全修复引导核对。");
            return record;
        }).ToArray();
    }
    public bool IsRetired(string id, string sourceKey, string? hash = null) => ReadRetired()
        .Any(r => r.Id == id || sourceKey.Length > 0 && r.SourceKey == sourceKey || hash != null && r.Hashes.Contains(hash));
    public void Retire(string id, string? revision, string reason, string sourceKey = "")
    {
        using var writer = RunCatalogWriteGate.Enter(RootPath);
        var directory = RunDir(id);
        if (IsRetired(id, ""))
        {
            // An old tombstone cannot authorize deletion of recovered or partially cleaned
            // material. Even a repeated explicit call needs manual repair, not a sweep.
            if (Path.Exists(directory)) throw new IOException("退役目录仍有材料，已停止清理；请使用安全修复引导核对。");
            return;
        }
        RunEntry? entry = null;
        byte[]? manifest = null;
        if (revision != null)
        {
            entry = Read(id);
            if (entry.Revision != revision) throw new InvalidOperationException("存档已变化，请重新确认。");
            manifest = File.ReadAllBytes(Path.Combine(directory, "manifest.json"));
        }
        else if (Path.Exists(directory)) throw new InvalidOperationException("缺少已确认的存档修订，原件保留；请使用安全修复引导核对。");
        var hashes = new HashSet<string>();
        if (entry != null)
        {
            CheckTree(directory);
            foreach (var file in Directory.EnumerateFiles(directory, "native-run.save", SearchOption.AllDirectories))
                hashes.Add(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
            if (!File.ReadAllBytes(Path.Combine(directory, "manifest.json")).AsSpan().SequenceEqual(manifest))
                throw new IOException("存档已变化，请重新确认。");
        }
        Directory.CreateDirectory(RetiredPath);
        var temporary = Path.Combine(RetiredPath, id + ".tmp");
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new RetiredRun(id, entry?.SourceKey is { Length: > 0 } key ? key : sourceKey, reason, hashes.ToArray()), Json));
        File.Move(temporary, Path.Combine(RetiredPath, id + ".json"));
        // Only this call's confirmed target is eligible. Never enumerate other retired IDs.
        if (entry != null)
        {
            CheckTree(directory);
            if (!File.ReadAllBytes(Path.Combine(directory, "manifest.json")).AsSpan().SequenceEqual(manifest))
                throw new IOException("存档已变化，退役材料保留；请使用安全修复引导核对。");
            Directory.Delete(directory, true);
        }
    }
    public void InspectRetired()
    {
        foreach (var record in ReadRetired())
            if (Path.Exists(RunDir(record.Id)))
                throw new IOException("退役目录仍有材料，可能是未完成清理或后来恢复的文件；浏览不会删除，请使用安全修复引导核对。");
    }
    // Compatibility entry point: no target/revision confirmation means no deletion.
    public void RetryRetired() => InspectRetired();
    public void Prune(RunEntry entry, params string[] pinned)
    {
        // Optional cleanup must not turn a successful native save into a failure.
        using var writer = RunCatalogWriteGate.TryEnter(RootPath);
        if (writer == null) return;
        var revisions = Path.Combine(RunDir(entry.Id), "revisions");
        if (!Directory.Exists(revisions)) return;
        CheckPlain(revisions);
        // Keep the gate from candidate selection through deletion: rollback
        // can make an old candidate current without adding a new revision.
        var ordered = Directory.EnumerateDirectories(revisions).Where(d => Guid.TryParseExact(Path.GetFileName(d),"N",out _))
            .OrderByDescending(Directory.GetLastWriteTimeUtc).ToArray();
        if (ordered.Length<=3 || !LanCrew.Plugin.Pin(this, entry, ref pinned)) return;
        // Read itself refuses an ID tombstone. Check both keys first; SameManifest
        // then proves they belong to the current head, all under the deletion gate.
        if (IsRetired(entry.Id,entry.SourceKey) || !SameManifest(entry,Read(entry.Id))) return;
        var migration = Path.Combine(RunDir(entry.Id), "manifest.schema1.backup");
        if (File.Exists(migration))
        {
            var old = JsonSerializer.Deserialize<RunEntry>(LanCrew.Plugin.ReadSyncJson(migration), Json) ?? throw new InvalidDataException("迁移备份无效。");
            ValidateId(old.Revision);
            if (old.Id!=entry.Id) throw new InvalidDataException("迁移备份与当前对局不匹配。");
            pinned = pinned.Append(old.Revision).ToArray();
        }
        var keep=new HashSet<string>(pinned,StringComparer.OrdinalIgnoreCase) { entry.Revision };
        foreach (var directory in ordered.Skip(3).Where(d => !keep.Contains(Path.GetFileName(d))))
        { CheckTree(directory); Directory.Delete(directory, true); }
    }

    public RunEntry Rename(string id, string name)
    {
        using var writer = RunCatalogWriteGate.Enter(RootPath);
        var current = Read(id);
        var next = current with { Name = ValidateName(name) };
        AtomicManifest(next,current,writer);
        return next;
    }

    // Mark only known refusals. Never infer a cause from localized IO messages.
    private static readonly object ManifestChanged = new();
    internal static string? RefusalCode(Exception failure) => failure.Data.Contains(ManifestChanged) ? "manifest-changed" :
        RunCatalogWriteGate.Busy(failure) ? "catalog-busy" : null;

    // Compare all persisted fields, but normalize formatting and legacy omissions.
    private static bool SameManifest(RunEntry head, RunEntry expected) => SameRevision(head,expected) &&
        Metadata(head).AsSpan().SequenceEqual(Metadata(expected));

    // Rename and rollback already own the gate from before their first read.
    // A staged publication must acquire it afresh after any asynchronous gap.
    private void AtomicManifest(RunEntry entry, RunEntry? expected, RunCatalogWriteGate? held)
    {
        bool publishing = held == null;
        using var writer = publishing ? RunCatalogWriteGate.Enter(RootPath) : null;
        var directory = RunDir(entry.Id);
        var manifest = Path.Combine(directory, "manifest.json");
        if (IsRetired(entry.Id,entry.SourceKey)) throw new InvalidOperationException("此对局已删除或结束，拒绝迟到保存。");
        var temp = Path.Combine(directory, ".manifest-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(temp, Metadata(entry));
            if (expected == null ? File.Exists(manifest) : !SameManifest(Read(entry.Id),expected))
                throw new IOException("多人存档已被更新或重命名，未覆盖当前修订。请重新核对存档。") { Data = { [ManifestChanged] = true } };
            var revisions = Path.Combine(directory,"revisions");
            var staging = Path.Combine(revisions,".staging-" + entry.Revision);
            var final = Path.Combine(revisions,entry.Revision);
            // Never expose a failed publication as a committed floor.
            if (publishing) Directory.Move(staging,final);
            try { File.Move(temp,manifest,overwrite: expected != null); }
            catch (Exception failure)
            {
                if (publishing) CleanupAfterFailure(failure,"LanCrew.ReturnStage",()=>Directory.Move(final,staging));
                throw;
            }
        }
        catch (Exception failure)
        {
            // On success Move already consumed this writer's temporary manifest.
            CleanupAfterFailure(failure,"LanCrew.DiscardManifest",()=>File.Delete(temp));
            throw;
        }
    }
}

// Local cooperating writers only. A tombstone can block *other* IDs by source,
// so all instances using this catalog root share one OS mutex. Never span await.
internal sealed class RunCatalogWriteGate : IDisposable
{
    [ThreadStatic] private static HashSet<string>? held;
    private readonly string name;
    private readonly Mutex mutex;
    private bool owned;

    private RunCatalogWriteGate(string name)
    {
        this.name = name;
        mutex = new Mutex(false, name);
    }

    private static readonly object Contended = new();
    internal static bool Busy(Exception failure) => failure.Data.Contains(Contended);
    internal static RunCatalogWriteGate Enter(string root) => TryEnter(root) ??
        throw new IOException("存档库正在写入，请刷新后重试。") { Data = { [Contended] = true } };

    internal static RunCatalogWriteGate? TryEnter(string root)
    {
        var path = Path.TrimEndingDirectorySeparator(root).ToUpperInvariant();
        var name = @"Global\LanCrew.Catalog." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        // Mutex itself is recursive: reject reentrant mutations from callbacks too.
        held ??= [];
        if (held.Contains(name)) return null;
        var gate = new RunCatalogWriteGate(name);
        try
        {
            try { gate.owned = gate.mutex.WaitOne(0); }
            catch (AbandonedMutexException) { gate.owned = true; } // caller must still recheck disk
            if (!gate.owned) { gate.Dispose(); return null; }
            held.Add(name);
            return gate;
        }
        catch { gate.Dispose(); throw; }
    }

    public void Dispose()
    {
        try
        {
            if (!owned) return;
            owned = false;
            held!.Remove(name);
            mutex.ReleaseMutex();
        }
        finally { mutex.Dispose(); }
    }
}
