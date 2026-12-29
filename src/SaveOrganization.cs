using System.Text.Json;
using System.Security.Cryptography;
using Sts2LanCoop.Core;

namespace LanCrew;
public static partial class Plugin
{
    const int OutcomeBatchLimit=4*1024*1024, EndingNoteLimit=4096;
    sealed record OutcomeEdit(RunEntry Entry,string Manifest,byte[]? Before,byte[] After,Outcome Expected);
    sealed record OutcomeBatch(string Id,string Root,ulong Owner,OutcomeEdit[] Edits);
    static string BatchRoot(RunCatalog c)=>Path.Combine(Plain(c.RootPath),"crew-outcome-batches");
    static string BatchPath(RunCatalog c,string id){
        if(!Guid.TryParseExact(id,"N",out _))throw new IOException("整理记录标识无效。");
        return Path.Combine(Plain(BatchRoot(c)),id+".json");
    }
    static byte[]? EndingBytes(RunCatalog c,RunEntry e){
        var path=NotePath(c,e);
        if(!Path.Exists(path))return null;
        if(new FileInfo(Plain(path)).Length>EndingNoteLimit)throw new IOException("结束标记异常，请先备份并检查。");
        return File.ReadAllBytes(path);
    }
    static bool EqualBytes(byte[]? a,byte[]? b)=>a==null?b==null:b!=null&&a.AsSpan().SequenceEqual(b);
    static string ManifestStamp(RunCatalog c,RunEntry e)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Plain(Path.Combine(Plain(Path.Combine(c.RootPath,e.Id)),"manifest.json")))));
    static void BatchContext(RunCatalog c,ulong owner){
        if(Active || Catalog.RootPath!=c.RootPath || Settings.PlayerId!=owner)throw new IOException("对局、配置档或身份已变化，请重新确认。");
    }
    // The same byte limit is applied before any write and when reading for undo.
    static byte[] BatchBytes(OutcomeBatch batch){
        var bytes=JsonSerializer.SerializeToUtf8Bytes(batch);
        if(bytes.Length>OutcomeBatchLimit)throw new IOException("本批次整理记录过大，未写入任何标记；请减少选择项后重试。");
        return bytes;
    }
    static OutcomeBatch PrepareOutcomeBatch(RunCatalog c,RunEntry[] entries,bool reopen){
        BatchContext(c,Settings.PlayerId);
        if(entries.Length is <1 or >SaveBrowse.PageSize || entries.Select(e=>e.Id).Distinct().Count()!=entries.Length)
            throw new IOException("每次只能整理当前页的不同存档。");
        var id=Guid.NewGuid().ToString("N");
        var directory=HistoryDirectory(c);var items=InspectCatalog(c);
        var edits=entries.Select(e=>{
            RequireCurrent(c,e);
            if(JsonSerializer.Serialize(c.Read(e.Id))!=JsonSerializer.Serialize(e))throw new IOException("列表已变化，请刷新后重新选择。");
            _=SaveBrowse.Preview(c,e);
            var before=EndingBytes(c,e);
            if(before!=null){
                var note=JsonSerializer.Deserialize<EndingNote>(before);
                if(note==null || !ValidNote(e,note))throw new IOException("结束标记不匹配，请先检查该项。");
            }
            var expected=StatusOf(c,e,directory,items);
            if(reopen==(expected==Outcome.Open))throw new IOException("结算状态已变化，请刷新后重新确认；未覆盖已确认的结算。");
            var after=JsonSerializer.SerializeToUtf8Bytes(Note(e,reopen?Outcome.Open:Outcome.Manual) with {Batch=id});
            if(after.Length>EndingNoteLimit)throw new IOException("本项结束标记过大，未写入；请先备份并检查索引。");
            return new OutcomeEdit(e,ManifestStamp(c,e),before,after,expected);
        }).ToArray();
        var batch=new OutcomeBatch(id,c.RootPath,Settings.PlayerId,edits);
        _=BatchBytes(batch);
        return batch;
    }
    static void CheckOutcomeEdit(RunCatalog c,OutcomeEdit edit,bool undo){
        RequireCurrent(c,edit.Entry);
        if(ManifestStamp(c,edit.Entry)!=edit.Manifest)throw new IOException("确认后存档已更新或改名，未覆盖。请刷新列表。");
        if(!EqualBytes(EndingBytes(c,edit.Entry),undo?edit.After:edit.Before))
            throw new IOException("结束标记已被其他操作修改，保留整理记录，请先核对。");
        if(!undo && StatusOf(c,edit.Entry,HistoryDirectory(c),InspectCatalog(c))!=edit.Expected)
            throw new IOException("确认后收到新的结算结果，未覆盖；请刷新后重新确认。");
    }
    static void WriteEndingBytes(RunCatalog c,RunEntry e,byte[]? bytes){
        var path=NotePath(c,e);
        if(bytes==null){File.Delete(path);return;}
        var temp=path+"."+Guid.NewGuid().ToString("N");
        try{
            using(var file=new FileStream(temp,FileMode.CreateNew,System.IO.FileAccess.Write,FileShare.None)){file.Write(bytes);file.Flush(true);}
            File.Move(temp,path,true);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
    // Journal first, then bounded per-entry changes. The marker itself carries the
    // transaction ID: no separate receipt can be lost in a crash after publication.
    // No retirement, payload writes, working slots or cloud operations participate.
    static string ApplyOutcomeBatch(RunCatalog c,OutcomeBatch batch){
        BatchContext(c,batch.Owner);
        if(batch.Root!=c.RootPath)throw new IOException("整理记录不属于此存档库。");
        var bytes=BatchBytes(batch);
        foreach(var edit in batch.Edits)CheckOutcomeEdit(c,edit,false);
        Directory.CreateDirectory(BatchRoot(c));
        var path=BatchPath(c,batch.Id);
        var temp=path+".pending";
        using(var file=new FileStream(temp,FileMode.CreateNew,System.IO.FileAccess.Write,FileShare.None)){
            file.Write(bytes);file.Flush(true);
        }
        // Keep a failed journal publication as recovery material, never replace an existing transaction.
        File.Move(temp,path);
        foreach(var edit in batch.Edits){
            BatchContext(c,batch.Owner);CheckOutcomeEdit(c,edit,false);WriteEndingBytes(c,edit.Entry,edit.After);
        }
        return batch.Id;
    }
    static string? LastOutcomeBatch(RunCatalog c){
        var root=BatchRoot(c);
        if(!Directory.Exists(root))return null;
        return Directory.EnumerateFiles(Plain(root),"*.json").Where(p=>!Path.Exists(p+".undone"))
            .OrderByDescending(File.GetLastWriteTimeUtc).Select(Path.GetFileNameWithoutExtension).FirstOrDefault();
    }
    static void UndoOutcomeBatch(RunCatalog c,string id){
        var path=BatchPath(c,id);
        if(new FileInfo(Plain(path)).Length>OutcomeBatchLimit || Path.Exists(path+".undone"))throw new IOException("整理记录无效或已撤销。");
        var batch=JsonSerializer.Deserialize<OutcomeBatch>(ReadSyncJson(path))??throw new IOException("整理记录损坏，已保留。");
        BatchContext(c,batch.Owner);
        if(batch.Id!=id || batch.Root!=c.RootPath || batch.Edits is not {Length:>0 and <=SaveBrowse.PageSize} ||
            batch.Edits.Select(e=>e.Entry.Id).Distinct().Count()!=batch.Edits.Length)throw new IOException("整理记录不匹配。");
        var owned=new List<OutcomeEdit>();
        foreach(var edit in batch.Edits){
            var after=JsonSerializer.Deserialize<EndingNote>(edit.After);
            if(after==null || after.State is not (Outcome.Open or Outcome.Manual) || !ValidNote(edit.Entry,after) || after.Batch!=id)
                throw new IOException("整理记录缺少有效批次归属，已保留，请人工核对；不会覆盖独立标记。");
            if(edit.Before!=null){
                var before=JsonSerializer.Deserialize<EndingNote>(edit.Before);
                if(before==null || !ValidNote(edit.Entry,before))throw new IOException("原结束标记无效。");
            }
            // An unwritten item, an already-undone item, and a later independent
            // action all lack this exact owned value. None may be rolled back.
            if(!EqualBytes(EndingBytes(c,edit.Entry),edit.After))continue;
            CheckOutcomeEdit(c,edit,true);owned.Add(edit);
        }
        foreach(var edit in owned){
            BatchContext(c,batch.Owner);CheckOutcomeEdit(c,edit,true);WriteEndingBytes(c,edit.Entry,edit.Before);
        }
        using var done=new FileStream(path+".undone",FileMode.CreateNew,System.IO.FileAccess.Write,FileShare.None);done.Flush(true);
    }
}
