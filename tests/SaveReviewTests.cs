using HarmonyLib;
using Sts2LanCoop.Core;
using System.Text.Json;
using System.Text.Json.Nodes;

static partial class Tests
{
    [ThreadStatic] static int evidenceDepth;
    static int evidencePayloadReads,previewPayloadReads,historyFileReads;
    static void EnterEvidence()=>evidenceDepth++;
    static void LeaveEvidence()=>evidenceDepth--;
    static void CountHistoryFile(string path){if(path.EndsWith(".run",StringComparison.Ordinal))historyFileReads++;}
    static Dictionary<string,byte[]> ByteTree(string root)=>Directory.GetFiles(root,"*",SearchOption.AllDirectories)
        .ToDictionary(p=>Path.GetRelativePath(root,p),File.ReadAllBytes);
    static void ExactTree(string root,Dictionary<string,byte[]> before,string message){
        var after=ByteTree(root);
        Check(after.Count==before.Count&&before.All(p=>after.TryGetValue(p.Key,out var data)&&data.AsSpan().SequenceEqual(p.Value)),message);
    }
    static void SaveReviewTests(){
        Hooks.Patch(AccessTools.Method(PluginType,"FinalHistory"),prefix:new HarmonyMethod(typeof(Tests),nameof(EnterEvidence)),finalizer:new HarmonyMethod(typeof(Tests),nameof(LeaveEvidence)));
        Hooks.Patch(AccessTools.Method(PluginType,"ReadSyncJson"),prefix:new HarmonyMethod(typeof(Tests),nameof(CountHistoryFile)));
        Active=false;
        try{
            Test("review: second write fails, independent same-state marker, restart undo owns only first",c=>{
                var a=BrowseSave(c);var b=BrowseSave(c,2);var original=ByteTree(c.RootPath);
                var batch=PrepareBatch(c,[a,b]);endingWrites=0;failEndingWrite=2;
                try{Fails<IOException>(()=>ApplyBatch(c,batch));}finally{failEndingWrite=0;}
                Change(b,"Manual");var independent=File.ReadAllBytes(EndPath(c,b));
                var id=Invoke<string>("LastOutcomeBatch",c);Catalog=new(c.RootPath);UndoBatch(Catalog,id);
                Check(State(a)=="Open"&&State(b)=="Manual"&&!File.Exists(EndPath(c,a)),"wrong undo ownership");
                Check(File.ReadAllBytes(EndPath(c,b)).AsSpan().SequenceEqual(independent),"independent Manual lost");
                foreach(var file in original)Check(File.ReadAllBytes(Path.Combine(c.RootPath,file.Key)).AsSpan().SequenceEqual(file.Value),"original changed");
                Console.WriteLine("OWNERSHIP first=restored second=independent-Manual-preserved restart=true original-files-byte-equal=true");
            });
            Test("review: repeated independent Manual and interrupted undo never inherit batch ownership",c=>{
                var a=BrowseSave(c);var b=BrowseSave(c,2);var id=ApplyBatch(c,PrepareBatch(c,[a,b]));
                Change(a,"Manual");var independent=File.ReadAllBytes(EndPath(c,a));UndoBatch(c,id);
                Check(State(b)=="Open"&&File.ReadAllBytes(EndPath(c,a)).AsSpan().SequenceEqual(independent),"same state acquired ownership");
                Change(a,"Open");var original=ByteTree(c.RootPath);id=ApplyBatch(c,PrepareBatch(c,[a,b]));endingWrites=0;failEndingWrite=2;
                try{Fails<IOException>(()=>UndoBatch(c,id));}finally{failEndingWrite=0;}
                Catalog=new(c.RootPath);UndoBatch(Catalog,id);Check(State(a)=="Open"&&State(b)=="Open","restart undo failed");
                foreach(var file in original.Where(p=>!p.Key.StartsWith("crew-outcome-batches/")))
                    Check(File.ReadAllBytes(Path.Combine(c.RootPath,file.Key)).AsSpan().SequenceEqual(file.Value),"undo originals lost");
            });
            Test("review: oversized journal rejected before writes; accepted large metadata batch survives restart undo",c=>{
                var a=BrowseSave(c);var b=BrowseSave(c,2);
                RunEntry Large(RunEntry e){e=e with {Slots=e.Slots.Select(s=>s.NativeId==1?s with {Deck=[new string('x',2300000)]}:s).ToList()};ManifestAs(c,e);return c.Read(e.Id);}
                a=Large(a);b=Large(b);var before=ByteTree(c.RootPath);
                Fails<IOException>(()=>PrepareBatch(c,[a,b]));ExactTree(c.RootPath,before,"oversized prepare wrote");
                var id=ApplyBatch(c,PrepareBatch(c,[a]));var journal=Path.Combine(c.RootPath,"crew-outcome-batches",id+".json");
                var size=new FileInfo(journal).Length;Check(size<=4*1024*1024&&size>2*1024*1024,"unexpected journal boundary");
                Catalog=new(c.RootPath);UndoBatch(Catalog,id);
                foreach(var file in before)Check(File.ReadAllBytes(Path.Combine(c.RootPath,file.Key)).AsSpan().SequenceEqual(file.Value),"large undo changed original");
                Check(!File.Exists(EndPath(c,a)),"large successful batch cannot undo");
                Console.WriteLine($"JOURNAL accepted_bytes={size} limit=4194304 oversized_pair=no-writes successful_single=undoable");
            });
            Test("review: ending-marker size bound is enforced before a journal or marker write",c=>{
                var e=BrowseSave(c);ManifestAs(c,e with {SourceKey=new string('s',5000)});e=c.Read(e.Id);var before=ByteTree(c.RootPath);
                Fails<IOException>(()=>PrepareBatch(c,[e]));ExactTree(c.RootPath,before,"oversized note was published");
            });
            foreach(var via in new[]{"history","marker"})foreach(bool afterPrepare in new[]{false,true})
            Test($"review: late {via} after cached list, after_prepare={afterPrepare}",root=>{
                var e=Won(root);var c=Catalog;var file=Path.Combine(HistoryPath,WinFile);var history=File.ReadAllBytes(file);File.Delete(file);
                Check(Browser().Any(i=>i.Entry?.Id==e.Id),"row absent before late evidence");
                var batch=afterPrepare?PrepareBatch(c,[e]):null;
                if(via=="history")File.WriteAllBytes(file,history);else Change(e,"Victory");
                var before=ByteTree(root.RootPath);
                Fails<IOException>(()=>Invoke("RequireOpen",c,e));
                if(afterPrepare)Fails<IOException>(()=>ApplyBatch(c,batch!));else Fails<IOException>(()=>PrepareBatch(c,[e]));
                Check(State(e)=="Victory"&&!Browser().Any(i=>i.Entry?.Id==e.Id),"late victory was replaced");
                ExactTree(root.RootPath,before,"late evidence refusal changed materials");
                Check(!Directory.Exists(Path.Combine(c.RootPath,"crew-outcome-batches")),"stale batch was published");
            });
            Test("review: unknown third-party history remains open and legacy optional fields stay unknown",root=>{
                var e=Won(root);var c=Catalog;var file=Path.Combine(HistoryPath,WinFile);var h=JsonNode.Parse(File.ReadAllText(file))!;
                h["is_custom_game"]=true;File.WriteAllText(file,h.ToJsonString());var before=ByteTree(root.RootPath);
                Invoke("RequireOpen",c,e);Check(State(e)=="Open"&&Browser().Any(i=>i.Entry?.Id==e.Id),"third-party result inferred");
                ExactTree(root.RootPath,before,"unknown protection wrote");
                var old=BrowseSave(c);var payload=JsonNode.Parse(c.ReadPayload(old))!.AsObject();payload.Remove("rng");
                old=c.Commit(old,JsonSerializer.SerializeToUtf8Bytes(payload));ManifestAs(c,old with {Schema=1});old=c.Read(old.Id);
                var preview=SaveBrowse.Preview(c,old);Check(preview.Seed=="未知"&&preview.Ascension==null&&preview.Seconds==null,"legacy optional data fabricated");
                Invoke("RequireOpen",c,old);
            });
            Test("review: missing mandatory players/character and slot/character mismatch are repair issues, not old saves",c=>{
                var good=BrowseSave(c);var damaged=new List<RunEntry>();
                foreach(var fault in new[]{"players","character","slot","role"}){
                    var e=BrowseSave(c,damaged.Count+2);var doc=JsonNode.Parse(c.ReadPayload(e))!.AsObject();
                    switch(fault){
                        case "players":doc.Remove("players");break;
                        case "character":doc["players"]![0]!.AsObject().Remove("character_id");break;
                        case "slot":doc["players"]![1]!["net_id"]=99;break;
                        case "role":e=e with {Slots=e.Slots.Select(s=>s.NativeId==1?s with {Character="SILENT"}:s).ToList()};break;
                    }
                    damaged.Add(c.Commit(e,JsonSerializer.SerializeToUtf8Bytes(doc)));
                }
                var v=Vault(c);var before=ByteTree(c.RootPath);var issues=Invoke<Array>("ScanIssues",c,v,42UL,CancellationToken.None);
                Check(issues.Length==4,"structural damage not reported");
                foreach(var e in damaged){Fails<InvalidDataException>(()=>SaveBrowse.Preview(c,e));Fails<InvalidDataException>(()=>Invoke("RequireOpen",c,e));}
                Check(PageItems(HistoryPage(c,HistoryInventory(c,0),0,0)).Cast<object>().Count(r=>Property<string?>(r,"Error")!=null)==4,"repair rows hidden");
                ExactTree(c.RootPath,before,"structural inspection modified materials");
            });
            Test("review: production BrowserScan and default recent page with real temporary history, 1207 entries",root=>{
                var winner=Won(root);var c=Catalog;
                Check(Invoke<string?>("HistoryDirectory",c)==HistoryPath,"temporary production profile binding");
                for(int i=0;i<1206;i++)BrowseSave(c,i);
                var before=ByteTree(root.RootPath);
                evidencePayloadReads=previewPayloadReads=historyFileReads=0;
                var scan=Invoke<Func<IReadOnlyList<CatalogItem>>>("BrowserScan",c);var browser=scan();
                Check(browser.Count==1206&&!browser.Any(i=>i.Id==winner.Id),"production browser ending filter");
                Check(evidencePayloadReads==1207&&previewPayloadReads==0&&historyFileReads==1,"browser IO accounting");
                Console.WriteLine($"MEASURE production_BrowserScan entries=1207 visible_candidates={browser.Count} preview_payload_reads={previewPayloadReads} outcome_payload_reads={evidencePayloadReads} history_file_reads={historyFileReads}");
                evidencePayloadReads=previewPayloadReads=historyFileReads=0;
                var rows=HistoryInventory(c,0,HistoryPath);var page=HistoryPage(c,rows,0,0);
                Check(rows.Length==1206&&PageItems(page).Length==12&&evidencePayloadReads==1207&&previewPayloadReads==12&&historyFileReads==1,"recent IO accounting");
                Console.WriteLine($"MEASURE default_recent entries=1207 rendered_rows=12 preview_payload_reads={previewPayloadReads} outcome_payload_reads={evidencePayloadReads} history_file_reads={historyFileReads}; controls measured separately in managed UI, not an engine timing");
                ExactTree(root.RootPath,before,"production scan changed files");
            });
        }finally{Active=true;Settings.PlayerId=42;}
    }
}
