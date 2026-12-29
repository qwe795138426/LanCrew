using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sts2LanCoop.Core;

// A lease authorizes one exact pair, never a pool of interchangeable historical hashes.
public sealed class WorkingSaveLease(string journal, string working)
{
    private static readonly object Gate = new(); // RunStorage can reopen the same journal during recovery.
    internal string WorkingPath => working;
    internal sealed record Pair([property: JsonRequired] string? Main, [property: JsonRequired] string? Backup);
    internal sealed record Ticket(Guid Id, Pair Current);
    private sealed record Lease([property: JsonRequired] byte[]? Original, [property: JsonRequired] byte[]? Backup,
        string[]? Allowed, Ticket? Ticket, bool Restoring = false, Pair? OriginalHashes = null,
        DateTime? MainUtc = null, DateTime? BackupUtc = null, Guid ReturnId = default, Pair? UploadPending = null);
    private static IOException Conflict() => new("多人主档或备份已变更，无法确认写入归属。已保留冲突文件和原件保护记录，请在「继续多人对局」中备份并恢复。");
    private static IOException Invalid() => new("多人工作槽保护记录损坏，未清理工作档。请保留记录和主档、备份后检查。");
    public bool Exists => File.Exists(journal);
    private static string? Hash(byte[]? bytes) => bytes == null ? null : Convert.ToHexString(SHA256.HashData(bytes));
    private static byte[]? Read(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw Conflict();
            return File.ReadAllBytes(path);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    internal sealed record Snapshot(string Path, byte[]? Main, byte[]? Backup)
    {
        internal Pair Hashes => new(Hash(Main), Hash(Backup));
    }
    internal Snapshot Inspect() => new(working, Read(working), Read(working + ".backup"));
    private Pair Current() => Inspect().Hashes;
    private static Pair Originals(Lease lease) => new(Hash(lease.Original), Hash(lease.Backup));
    private Lease Load() => Parse(Read(journal) ?? throw Invalid());
    private static Lease Parse(byte[] bytes)
    {
        Lease lease;
        try { lease = JsonSerializer.Deserialize<Lease>(bytes) ?? throw Invalid(); }
        catch (JsonException ex) { throw new IOException(Invalid().Message, ex); }
        if (lease.Ticket is {} ticket)
        {
            if (ticket.Id == Guid.Empty || ticket.Current == null || lease.OriginalHashes != Originals(lease)) throw Invalid();
        }
        // Legacy Allowed included unverified observations. Use it only to check the originals.
        else if (lease.Allowed == null || lease.Original != null && !lease.Allowed.Contains(Hash(lease.Original)) ||
            lease.Backup != null && !lease.Allowed.Contains(Hash(lease.Backup))) throw Invalid();
        if (lease.UploadPending is {} pending && (lease.Ticket == null || pending.Main == null || pending != lease.OriginalHashes))
            throw Invalid();
        return lease;
    }
    private void Write(Lease lease, bool replace = true) => WriteRecord(journal, JsonSerializer.SerializeToUtf8Bytes(lease), replace);
    private static void WriteRecord(string destination, byte[] bytes, bool replace)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (!File.ReadAllBytes(temp).AsSpan().SequenceEqual(bytes)) throw Invalid();
            File.Move(temp, destination, replace);
        }
        finally { File.Delete(temp); }
    }

    // Startup may upload the rest of the account before this lease is returned.
    // Persist only hashes from the validated journal, never from the borrowed files.
    private string PendingPath => journal + ".cloud-pending";
    // An unmarked journal after a crash cannot distinguish an ordinary loan
    // from a failed decision write. Only the acquiring process can vouch for a
    // plain return; losing this set can never authorize an upload.
    private static readonly Dictionary<string, Guid> LocalReturns = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private string ReturnKey => Path.GetFullPath(journal);
    private bool NeedsBackup(Lease lease) => lease.Original != null && lease.UploadPending == null &&
        (!LocalReturns.TryGetValue(ReturnKey, out var id) || id != lease.ReturnId);

    internal void BlockPlainReturn()
    {
        lock (Gate) LocalReturns.Remove(ReturnKey);
    }

    internal void DeferUpload()
    {
        lock (Gate)
        {
            LocalReturns.Remove(ReturnKey); // even opening the journal may fail
            var lease = Load();
            if (lease.Original == null) return;
            if (lease.UploadPending == null)
            {
                // Write ahead of the sidecar, and never infer intent from a
                // download, a legacy Allowed list or a live working file.
                if (lease.Ticket == null) throw Invalid();
                lease = lease with { UploadPending = lease.OriginalHashes };
                Write(lease);
                var persisted = Load();
                if (persisted.Ticket != lease.Ticket || persisted.UploadPending != lease.UploadPending) throw Conflict();
            }
            PublishPending(lease);
        }
    }
    // A failed first sidecar write still leaves an authoritative decision in
    // the lease. Never re-probe the remote on that borrowed-slot path. An
    // ordinary download can publish an existing decision, never create one.
    internal bool NeedsFirstUploadProbe(bool upload)
    {
        lock (Gate)
        {
            try
            {
                var lease = Load();
                if (lease.UploadPending != null || !upload)
                {
                    PublishPending(lease);
                    return false;
                }
                return ReadPending() == null;
            }
            catch
            {
                // Do not allow the current process to discard originals when
                // startup cannot establish whether an upload was deferred.
                if (upload) LocalReturns.Remove(ReturnKey);
                throw;
            }
        }
    }
    private void PublishPending(Lease lease)
    {
        if (lease.UploadPending is not {} expected) return;
        if (DeferredUpload() == null)
            WriteRecord(PendingPath, JsonSerializer.SerializeToUtf8Bytes(new Pending(expected.Main, expected.Backup, true)), false);
        // A previous submission for the same pair may still await verification.
        // Republishing its journal must never rearm that record.
        if (DeferredUpload() != expected) throw Conflict();
    }
    // Old pair-only records may already have been submitted. Missing authority
    // therefore means verify-only, not permission to fill an empty remote.
    private sealed record Pending([property: JsonRequired] string? Main, [property: JsonRequired] string? Backup,
        bool CanSubmit = false)
    {
        internal Pair Hashes => new(Main, Backup);
    }
    private Pending? ReadPending()
    {
        if (Read(PendingPath) is not {} bytes) return null;
        try { return JsonSerializer.Deserialize<Pending>(bytes) is { Main: not null } entry ? entry : throw Invalid(); }
        catch (JsonException ex) { throw new IOException(Invalid().Message, ex); }
    }
    internal Pair? DeferredUpload()
    {
        lock (Gate) return ReadPending()?.Hashes;
    }
    // Consume before invoking the backend, not after its acknowledgement: a
    // synchronous throw, faulted task or failed cleanup may all follow a commit.
    internal bool ConsumeUpload(Pair pending, Pair observed)
    {
        lock (Gate)
        {
            var entry = RequirePending(pending, observed);
            if (!entry.CanSubmit) return false;
            SetAuthority(entry, observed, false);
            return true;
        }
    }
    private Pending RequirePending(Pair pending, Pair observed)
    {
        if (Read(journal) != null || ReadPending() is not {} entry || entry.Hashes != pending || Current() != observed)
            throw Conflict();
        return entry;
    }
    private void SetAuthority(Pending entry, Pair observed, bool allowed)
    {
        var next = entry with { CanSubmit = allowed };
        WriteRecord(PendingPath, JsonSerializer.SerializeToUtf8Bytes(next), true);
        if (RequirePending(entry.Hashes, observed) != next) throw Conflict();
    }
    // Only the caller that just consumed this pair can undo the transition,
    // only if no remote was observed and the writer was never invoked.
    internal void CancelUnsubmittedProbe(Pair pending, Pair observed)
    {
        lock (Gate)
        {
            var entry = RequirePending(pending, observed);
            if (entry.CanSubmit) throw Conflict();
            SetAuthority(entry, observed, true);
        }
    }
    internal void FinishUpload(Pair pending, Pair observed, DateTime? timestamp)
    {
        lock (Gate)
        {
            if (RequirePending(pending, observed).CanSubmit) throw Conflict();
            if (timestamp.HasValue) File.SetLastWriteTimeUtc(working, timestamp.Value);
            File.Delete(PendingPath);
        }
    }
    internal void Acquire(Snapshot approved)
    {
        lock (Gate)
        {
            if (Exists) throw new InvalidOperationException("上次多人工作槽尚未归还，请先恢复。");
            var expected = approved.Hashes;
            if (approved.Path != working || Current() != expected)
                throw new IOException("多人主档、备份或配置档在确认期间变化，未借用工作槽，请重新检查。");
            var ticket = new Ticket(Guid.NewGuid(), expected);
            // CloudSaveStore treats *any* timestamp difference as a download, which
            // would rotate the restored main over the player's original backup.
            Write(new(approved.Main, approved.Backup, null, ticket, OriginalHashes: expected, ReturnId: ticket.Id,
                MainUtc: approved.Main == null ? null : File.GetLastWriteTimeUtc(working),
                BackupUtc: approved.Backup == null ? null : File.GetLastWriteTimeUtc(working + ".backup")), false);
            var saved = Load();
            if (saved.Ticket != ticket || saved.ReturnId != ticket.Id || saved.OriginalHashes != expected || Current() != expected) throw Conflict();
            LocalReturns[ReturnKey] = ticket.Id;
        }
    }
    internal Ticket BeginWrite()
    {
        lock (Gate)
        {
            var lease = Load();
            if (lease.Restoring || lease.Ticket is not {} ticket) throw Conflict();
            return ticket;
        }
    }
    private Lease Require(Ticket ticket)
    {
        var lease = Load();
        if (lease.Restoring || lease.Ticket != ticket) throw Conflict();
        return lease;
    }
    // The native store reports some deletion errors only in its log. Give it a unique,
    // verified name, never the public name that another writer could have replaced.
    internal Ticket DeleteEndingFile(Ticket ticket, bool backup, Action requireSession, Action<string> delete)
    {
        lock (Gate)
        {
            requireSession();
            var lease = Require(ticket);
            var before = ticket.Current;
            if (Current() != before) throw Conflict();
            var expected = backup ? before.Backup : before.Main;
            if (expected == null) return ticket;
            var after = backup ? before with { Backup = null } : before with { Main = null };
            var path = backup ? working + ".backup" : working;
            var suffix = ".lan-end-" + Guid.NewGuid().ToString("N");
            var claimed = path + suffix;
            File.Move(path, claimed);
            try
            {
                requireSession();
                Require(ticket);
                if (Current() != after || Hash(Read(claimed)) != expected) throw Conflict();
                try { delete(suffix); }
                finally
                {
                    // Persist each proven removal even if the store threw after removing it.
                    requireSession();
                    Require(ticket);
                    if (Read(claimed) == null && Current() == after)
                    {
                        ticket = new(Guid.NewGuid(), after);
                        Write(lease with { Ticket = ticket });
                    }
                }
            }
            finally
            {
                if (File.Exists(claimed)) File.Move(claimed, path);
            }
            if (Current() != ticket.Current) throw Conflict();
            return ticket;
        }
    }
    // Check immediately before each native rotation, including extension writes and retries.
    internal Pair BeforeRotation(Ticket ticket, Pair before, string? written)
    {
        lock (Gate)
        {
            Require(ticket);
            var now = Current();
            if (written == null ? now != before : !IsWrite(before, written, now)) throw Conflict();
            return now;
        }
    }
    // Godot writes a temporary file asynchronously. A check at WriteFileAsync entry
    // alone cannot protect a replacement made while that write was in flight.
    internal Pair Install(Ticket ticket, Pair expected, bool backup, string hash)
    {
        lock (Gate)
        {
            Require(ticket);
            var path = backup ? working + ".backup" : working;
            var prior = backup ? expected.Backup : expected.Main;
            var previous = path + ".lan-previous-" + Guid.NewGuid().ToString("N");
            if (Current() != expected || Hash(Read(path + ".tmp")) != hash) throw Conflict();
            try
            {
                if (prior != null)
                {
                    File.Move(path, previous);
                    if (Hash(Read(previous)) != prior) throw Conflict();
                }
                File.Move(path + ".tmp", path);
                var result = backup ? expected with { Backup = hash } : expected with { Main = hash };
                if (Current() != result) throw Conflict();
                if (prior != null) File.Delete(previous);
                return result;
            }
            catch
            {
                if (File.Exists(previous) && !File.Exists(path)) File.Move(previous, path);
                throw;
            }
        }
    }
    private static bool IsWrite(Pair before, string hash, Pair now) => now.Main == hash &&
        (now.Backup == before.Backup || before.Main != null && now.Backup == before.Main);
    internal void ObserveHash(Ticket ticket, Pair before, string hash)
    {
        lock (Gate)
        {
            var lease = Load();
            if (lease.Restoring || lease.Ticket != ticket) throw Conflict();
            // GodotFileIo copies the preceding main to .backup, or leaves the backup unchanged.
            var now = Current();
            if (!IsWrite(before, hash, now)) throw Conflict();
            Write(lease with { Ticket = new(Guid.NewGuid(), now) });
        }
    }
    private static bool Matches(Lease lease, Pair current)
    {
        var original = Originals(lease);
        var expected = lease.Ticket?.Current ?? original;
        // Absence is authorized only by acquisition, a verified deletion or a resumed restore.
        bool Safe(string? actual, string? prior, string? restored) => actual == prior || lease.Restoring && actual == restored;
        return Safe(current.Main, expected.Main, original.Main) && Safe(current.Backup, expected.Backup, original.Backup);
    }
    public bool HasConflict()
    {
        lock (Gate)
        {
            if (!Exists) return false;
            var lease = Load();
            return !Matches(lease, Current()) || NeedsBackup(lease);
        }
    }
    // Explicit conflict resolution keeps a verified independent copy of all three files first.
    public string PreserveConflictAndRestore(string backupRoot)
    {
        lock (Gate)
        {
            var journalBytes = Read(journal) ?? throw Invalid();
            var lease = Parse(journalBytes);
            var main = Read(working); var fallback = Read(working + ".backup");
            var destination = Path.GetFullPath(Path.Combine(backupRoot, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")));
            if (new[] { journal, working, working + ".backup" }.Any(p => Path.GetFullPath(p).StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("恢复备份目录不能包含工作文件。");
            Directory.CreateDirectory(destination);
            void Copy(string name, byte[]? data)
            {
                if (data == null) return;
                var path = Path.Combine(destination, name);
                File.WriteAllBytes(path, data);
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) throw Conflict();
            }
            Copy("lease.json", journalBytes);
            Copy("current_run_mp.save", main);
            Copy("current_run_mp.save.backup", fallback);
            var pair = new Pair(Hash(main), Hash(fallback));
            if (Current() != pair || !File.ReadAllBytes(journal).AsSpan().SequenceEqual(journalBytes)) throw Conflict();
            var id = Guid.NewGuid();
            Write(lease with { Allowed = null, Ticket = new(id, pair), OriginalHashes = Originals(lease), Restoring = true, ReturnId = id });
            LocalReturns[ReturnKey] = id; // independent copies verified; no cloud authority added
            Restore();
            return destination;
        }
    }
    public void Restore()
    {
        lock (Gate)
        {
            if (!Exists) return;
            var lease = Load();
            var before = Current();
            if (!Matches(lease, before)) throw Conflict();
            if (NeedsBackup(lease)) throw new IOException("无法确认上次多人档同步状态，请在「继续多人对局」中备份并恢复。");
            PublishPending(lease);
            var original = Originals(lease);
            if (!lease.Restoring) Write(lease with { Restoring = true });
            var record = File.ReadAllBytes(journal);
            void Require(Pair expected)
            {
                if (Current() != expected || !File.ReadAllBytes(journal).AsSpan().SequenceEqual(record)) throw Conflict();
            }
            Require(before);
            RestoreFile(working, before.Main, lease.Original);
            Require(before with { Main = original.Main });
            RestoreFile(working + ".backup", before.Backup, lease.Backup);
            Require(original);
            // Older journals contain only the bytes. Never invent a cloud timestamp.
            if (original.Main != null && lease.MainUtc is {} main) File.SetLastWriteTimeUtc(working, main);
            if (original.Backup != null && lease.BackupUtc is {} backup) File.SetLastWriteTimeUtc(working + ".backup", backup);
            Require(original);
            if (lease.UploadPending is {} pending && DeferredUpload() != pending) throw Conflict();
            File.Delete(journal);
            LocalReturns.Remove(ReturnKey);
        }
    }
    private static void RestoreFile(string path, string? expected, byte[]? original)
    {
        if (expected == Hash(original)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".lan-restore-" + Guid.NewGuid().ToString("N");
        var displaced = temp + ".previous";
        try
        {
            if (original != null) File.WriteAllBytes(temp, original);
            // Never overwrite or delete by the working name after a check. Claim the file by
            // rename, verify what actually moved, and install the original with no replacement.
            if (expected != null)
            {
                File.Move(path, displaced);
                if (Hash(Read(displaced)) != expected) throw Conflict();
            }
            if (original != null) File.Move(temp, path);
            if (expected != null) File.Delete(displaced);
        }
        catch
        {
            if (File.Exists(displaced) && !File.Exists(path)) File.Move(displaced, path);
            throw;
        }
        finally { File.Delete(temp); }
    }
}
