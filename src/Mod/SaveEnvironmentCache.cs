using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// One publication for the digest and the evidence it was computed from. Never
// let a late scan resurrect a snapshot invalidated by a newer failure.
internal sealed class SaveEnvironmentCache(Func<long> now)
{
    internal const long Lifetime = 300_000;
    private sealed record Snapshot(string Digest, List<SyncMod> Profile, long At, long Scan);
    private Snapshot? current;
    private long generation;
    private readonly object gate = new();
    internal long Begin()
    {
        // Refreshing a menu does not unload the running gameplay modules.
        lock (gate) return ++generation;
    }
    internal void Publish(long scan, IEnumerable<SyncMod> inventory)
    {
        try { PublishChecked(scan,inventory); }
        finally { RejectUnpublished(scan); }
    }
    internal void RejectUnpublished(long scan)
    {
        // Completed invalid scans still revoke evidence. Never revoke a later scan.
        lock(gate) if(scan==generation && current?.Scan!=scan) current=null;
    }
    private void PublishChecked(long scan,IEnumerable<SyncMod> inventory)
    {
        var loaded = inventory.Where(m=>m.Loaded).Select(m=>m with
        {
            Files=[], Directory="", Manifest=null, FileNotes=[], Dependencies=[..m.Dependencies]
        }).ToList();
        if (loaded.Any(m=>m.Id is "sts2_lan_coop" or "Sts2LanLinux")) return;
        // Historical versions are valid as save evidence only, never as the running core.
        if (loaded.Any(m=>m.Id==ModSyncRules.CoreId && m.Version!=LanCrew.Plugin.Version)) return;
        var required = ModSyncRules.Required(new SyncProfile { Mods=loaded });
        if (loaded.Any(m=>required.Contains(m.Id) && (!string.IsNullOrEmpty(m.Unavailable) ||
            string.IsNullOrWhiteSpace(m.Fingerprint) || m.Fingerprint == ModSyncRules.Fingerprint([])))) return;
        var digest = ModSyncInventory.EnvironmentHash(loaded);
        if (!ModSyncInventory.MatchesSave(new RunEntry { ModEnvironment=digest, ModProfile=loaded },digest)) return;
        lock (gate) if (generation == scan) current = new(digest, loaded, now(), scan);
    }
    private Snapshot? Runtime(){lock(gate)return current;}
    private Snapshot? Fresh()
    {
        lock (gate) return current is {} snapshot && snapshot.Scan==generation && now()-snapshot.At is >=0 and <Lifetime ? snapshot : null;
    }
    // Read-only preview evidence; never use this in place of a fresh join check.
    internal long? PreviewScan => Fresh()?.Scan;
    internal List<SyncMod> Preview(out long? scan)
    {
        var snapshot=Fresh();
        scan=snapshot?.Scan;
        return snapshot?.Profile.Select(m=>m with {Dependencies=[..m.Dependencies]}).ToList() ?? [];
    }
    internal string Digest => Runtime()?.Digest ?? "";
    internal RunEntry Stamp(RunEntry summary, RunEntry? previous)
    {
        var snapshot = Runtime() ?? throw new IOException("模组清单未完成或检查失败，原档已保留。请检查模组后重试保存。");
        if (previous != null && !ModSyncInventory.MatchesSave(previous,snapshot.Digest))
            throw new IOException("保存点模组环境不明或已变化，未覆盖旧档。请恢复原模组后重试。");
        return summary with { Schema=2, LegacyPayload=null, ModEnvironment=snapshot.Digest,
            ModProfile=snapshot.Profile.Select(m=>m with { Dependencies=[..m.Dependencies] }).ToList() };
    }
}
