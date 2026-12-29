using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Only pass managed values to the worker. Game singletons and scope paths must
// always be resolved by the caller on the game thread.
internal sealed class VerifiedSave
{
    private VerifiedSave(RunCatalog catalog, RunEntry entry, long generation, byte[] bytes)
        => (Catalog,Entry,Generation,Bytes)=(catalog,entry,generation,bytes);
    internal RunCatalog Catalog { get; }
    internal RunEntry Entry { get; }
    internal long Generation { get; }
    internal byte[] Bytes { get; }
    internal long WriteVersion { get; } = SaveLibrary.WriteVersion;
    internal string? CachedRoom { get; private init; }
    internal static Task<VerifiedSave> FromReadAhead(RunCatalog catalog, RunEntry entry, long generation, byte[] bytes, string room, CancellationToken stop) => Task.Run(()=>
    {
        catalog.CheckReadAhead(entry,bytes,stop);
        stop.ThrowIfCancellationRequested();
        return new VerifiedSave(catalog,entry,generation,bytes){CachedRoom=room};
    },stop);
    private DateTime? recheckedWrite;
    private FileInfo PayloadFile() => new(Path.Combine(Catalog.RootPath,Entry.Id,"revisions",Entry.Revision,"native-run.save"));
    internal static Task<VerifiedSave> Read(RunCatalog catalog, RunEntry entry, long generation, CancellationToken stop) => Task.Run(()=>
    {
        var bytes = catalog.ReadPayload(entry);
        stop.ThrowIfCancellationRequested();
        return new VerifiedSave(catalog,entry,generation,bytes);
    },stop);
    internal Task Recheck(CancellationToken stop) => Task.Run(()=>
    {
        var writeTime=PayloadFile().LastWriteTimeUtc;
        var matches = Catalog.PayloadMatches(Entry, Bytes);
        stop.ThrowIfCancellationRequested();
        if (!matches || PayloadFile().LastWriteTimeUtc!=writeTime)
            throw new IOException("保存点内容已改变，请重新确认。");
        recheckedWrite=writeTime;
    },stop);
    internal void RequireCurrent(RunCatalog catalog, RunEntry? active, long generation, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (recheckedWrite is {} writeTime)
        {
            var file=PayloadFile();
            if(file.Length!=Bytes.Length || file.LastWriteTimeUtc!=writeTime) throw new IOException("提交前保存点文件已更新，请重试。");
        }
        if (active==null || Generation!=generation || Catalog.RootPath!=catalog.RootPath ||
            !RunCatalog.SameRevision(Entry,active) || !RunCatalog.SameRevision(Entry,catalog.Read(Entry.Id)))
            throw new IOException("对局或保存点已变化，请重新确认。");
    }
}
