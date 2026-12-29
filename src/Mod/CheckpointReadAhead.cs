using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// One private, single-use buffer (<=16 MiB). Never queue speculative work behind
// a slow read. Discarding a slot does not make an old worker eligible to publish.
internal sealed class CheckpointReadAhead
{
    private sealed record Item(RunEntry Entry, byte[] Bytes, string Room);
    private Task<Item?>? worker;
    private (string Root,string Session,long Generation,long Write,string Revision)? key;
    private readonly object sync = new();
    internal void Clear() { lock(sync) { key=null; if(worker?.IsCompleted==true)worker=null; } }
    internal Task Warm(RunCatalog catalog, RunEntry entry, string session, long generation, long write)
    {
        lock(sync)
        {
            var next=(catalog.RootPath,session,generation,write,entry.Revision);
            if(key==next)return worker!;
            Clear();
            if(worker!=null || entry.SourceKey.Length==0 || entry.Kind!=RunKind.Lan)return Task.CompletedTask;
            key=next;
            worker=Task.Run<Item?>(()=>
            {
                using var work=FrameWork.Measure(FrameWork.Kind.ReadAhead);
                try
                {
                    var current=catalog.Read(entry.Id);
                    if(!RunCatalog.SameRevision(current,entry))return null;
                    var bytes=catalog.ReadPayload(current);
                    return new(current,bytes,LanCrew.Plugin.Room(bytes));
                }
                catch(Exception) { FrameWork.Failed(FrameWork.Kind.ReadAhead);return null; } // A miss always uses the normal checked read.
            });
            return worker;
        }
    }
    internal Task<VerifiedSave> Read(RunCatalog catalog, RunEntry entry, string session, long generation, long write, CancellationToken stop)
    {
        Item? item=null;
        lock(sync)
        {
            if(key==(catalog.RootPath,session,generation,write,entry.Revision) && worker?.IsCompletedSuccessfully==true)
                item=worker.Result;
            Clear();
        }
        return item!=null && RunCatalog.SameRevision(item.Entry,entry)
            ? VerifiedSave.FromReadAhead(catalog,entry,generation,item.Bytes,item.Room,stop)
            : VerifiedSave.Read(catalog,entry,generation,stop);
    }
}
