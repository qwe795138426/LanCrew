using HarmonyLib;
using Sts2LanCoop.Core;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

static partial class Tests
{
    static int pageReads,floorScans,endingWrites,failEndingWrite;
    static void CountPageRead(){pageReads++;if(evidenceDepth>0)evidencePayloadReads++;else previewPayloadReads++;}
    static void CountFloorScan()=>floorScans++;
    static void FailEndingWrite(){if(++endingWrites==failEndingWrite)throw new IOException("TEST_PARTIAL_BATCH");}
    static T Property<T>(object value,string name)=>(T)AccessTools.Property(value.GetType(),name).GetValue(value)!;
    static Array HistoryInventory(RunCatalog c,int tab,string? history=null)=>Invoke<Array>("ScanHistory",c,42UL,tab,CancellationToken.None,history);
    static object HistoryPage(RunCatalog c,Array rows,int tab,int index,SaveFilter? filter=null,string? expanded=null,CancellationToken token=default)=>
        Invoke<object>("PageHistory",c,rows,tab,filter??new SaveFilter(),index,token,expanded);
    static Array PageItems(object page)=>Property<Array>(page,"Items");
    static object PrepareBatch(RunCatalog c,RunEntry[] entries,bool reopen=false)=>Invoke<object>("PrepareOutcomeBatch",c,entries,reopen);
    static string ApplyBatch(RunCatalog c,object batch)=>Invoke<string>("ApplyOutcomeBatch",c,batch);
    static void UndoBatch(RunCatalog c,string id)=>Invoke("UndoOutcomeBatch",c,id);
    static string EndPath(RunCatalog c,RunEntry e)=>Invoke<string>("NotePath",c,e);
    static RunEntry BrowseSave(RunCatalog c,int floor=1){
        var json=JsonNode.Parse(Payload(floor))!;
        foreach(var player in json["players"]!.AsArray())player!["character_id"]="CHARACTER.IRONCLAD";
        var bytes=JsonSerializer.SerializeToUtf8Bytes(json);
        return c.Commit(new(){Owner=42,GameVersion="v0.115.0",Name="Test",PlayerCount=3,Act=1,Floor=floor,
            SourceKey=SourceKey(bytes),ModEnvironment=ModSyncRules.Digest("[]"u8.ToArray()),
            Slots=[new(){NativeId=1},new(){NativeId=2},new(){NativeId=3}]},bytes);
    }
    static void SaveStageTests(){
        Hooks.Patch(AccessTools.Method(typeof(RunCatalog),nameof(RunCatalog.ReadPayload)),prefix:new HarmonyMethod(typeof(Tests),nameof(CountPageRead)));
        Hooks.Patch(AccessTools.Method(PluginType,"ScanFloors"),prefix:new HarmonyMethod(typeof(Tests),nameof(CountFloorScan)));
        Hooks.Patch(AccessTools.Method(PluginType,"WriteEndingBytes"),prefix:new HarmonyMethod(typeof(Tests),nameof(FailEndingWrite)));
        Test("1207 disk entries: metadata scan, 12-item pages, no hidden floor reads",c=>{
            for(int i=0;i<1207;i++){
                var e=BrowseSave(c,i);
                ManifestAs(c,e with {SavedAt=DateTimeOffset.UnixEpoch.AddDays(i),Slots=e.Slots.Select(s=>s with {Character="IRONCLAD",CharacterTitle="铁甲战士"}).ToList()});
            }
            var before=Tree(c.RootPath);pageReads=floorScans=0;
            var clock=Stopwatch.StartNew();var rows=HistoryInventory(c,1);var scanMs=clock.Elapsed.TotalMilliseconds;
            Check(rows.Length==1207&&pageReads==0&&floorScans==0,"eager metadata hydration");
            var seen=new HashSet<string>();int pages=0;
            for(int index=0;index<101;index++){
                var page=HistoryPage(c,rows,1,index);var items=PageItems(page);pages++;
                Check(items.Length==(index==100?7:12)&&Property<int>(page,"Total")==1207,"page size");
                foreach(var row in items)Check(seen.Add(Property<RunEntry>(row!,"Entry").Id),"duplicate page entry");
                if(index==0)Check(pageReads==12&&floorScans==0,"first page read all saves");
            }
            Check(seen.Count==1207&&floorScans==0,"lost entries/eager floors");
            var first=Property<RunEntry>(PageItems(HistoryPage(c,rows,1,0)).GetValue(0)!,"Entry");
            HistoryPage(c,rows,1,0,expanded:first.Id);Check(floorScans==1,"expansion scanned hidden saves");
            Check(Property<int>(HistoryPage(c,rows,1,9999),"Index")==100,"last page clamp");
            using var cancel=new CancellationTokenSource();cancel.Cancel();var reads=pageReads;
            Fails<OperationCanceledException>(()=>HistoryPage(c,rows,1,0,token:cancel.Token));Check(pageReads==reads,"cancelled page read");
            Check(Tree(c.RootPath).SequenceEqual(before),"browse mutated files");
            Console.WriteLine($"MEASURE entries=1207 pages={pages} first_page_payloads=12 hidden_floor_scans=0 metadata_ms={scanMs:F2}; managed disk fixture, not engine timing");
        });
        Test("inclusive local dates, character, floors, invalid filters and page reset",c=>{
            var e=BrowseSave(c) with {SavedAt=new DateTimeOffset(2026,1,2,12,0,0,TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026,1,2))),Floor=9,
                Slots=[new(){NativeId=1,Character="IRONCLAD",CharacterTitle="铁甲战士"},new(){NativeId=2,Character="SILENT",CharacterTitle="静默猎手"},new(){NativeId=3}]};
            Check(SaveFilter.Parse("2026-01-02","2026-01-02","铁甲","9","9").Matches(e),"inclusive date/floor");
            Check(SaveFilter.Parse("","","silent","","").Matches(e),"character ID/case");
            foreach(var f in new[]{new SaveFilter(To:new DateOnly(2026,1,1)),new SaveFilter(From:new DateOnly(2026,1,3)),new SaveFilter(Character:"缺失"),new SaveFilter(MinFloor:10),new SaveFilter(MaxFloor:8)})Check(!f.Matches(e),"filter accepted mismatch");
            foreach(var input in new[]{("2026-02-30","","",""),("2026-01-03","2026-01-01","",""),("","","-1",""),("","","10","9"),("","","x","")})
                Fails<InvalidDataException>(()=>SaveFilter.Parse(input.Item1,input.Item2,"",input.Item3,input.Item4));
            Check(SaveBrowse.Page(new[]{e},100).Index==0&&SaveBrowse.Page(Array.Empty<RunEntry>(),100).Items.Length==0,"filtered page clamp");
        });
        Test("verified preview of seed ascension duration, old format unknowns, unchanged bytes",c=>{
            var e=BrowseSave(c);var json=JsonNode.Parse(c.ReadPayload(e))!;json["ascension"]=17;json["run_time"]=3661;
            e=c.Commit(e with {Slots=e.Slots.Select(s=>s with {CharacterTitle="测试角色"}).ToList()},JsonSerializer.SerializeToUtf8Bytes(json));
            var before=Tree(c.RootPath);var p=SaveBrowse.Preview(c,e);
            Check(p.Seed=="TESTSEED"&&p.Ascension==17&&p.Seconds==3661&&p.Text.Contains("01:01:01")&&p.Characters.Contains("测试角色"),"preview values");
            Check(Tree(c.RootPath).SequenceEqual(before),"preview wrote metadata");
            var legacy=BrowseSave(c,2);ManifestAs(c,legacy with {Schema=1});legacy=c.Read(legacy.Id);
            p=SaveBrowse.Preview(c,legacy);Check(p.Ascension==null&&p.Seconds==null&&p.Text.Contains("未知"),"old save fabricated fields");
            File.WriteAllText(FileAt(c,legacy,"native-run.save"),"bad");Fails<InvalidDataException>(()=>SaveBrowse.Preview(c,legacy));
        });
        Test("corrupt manifests/payloads, missing revision and JSON types are visible and read-only",c=>{
            var good=BrowseSave(c);var broken=BrowseSave(c,2);File.WriteAllText(Manifest(c,broken),"{");
            var payload=BrowseSave(c,3);File.WriteAllText(FileAt(c,payload,"native-run.save"),"bad");
            var missing=BrowseSave(c,4);File.Delete(FileAt(c,missing,"native-run.save"));
            var fields=BrowseSave(c,5);ManifestAs(c,fields with {Slots=fields.Slots.Select(s=>s with {Deck=null!}).ToList()});
            var types=BrowseSave(c,6);var doc=JsonNode.Parse(c.ReadPayload(types))!;doc["run_time"]="wrong";types=c.Commit(types,JsonSerializer.SerializeToUtf8Bytes(doc));
            var v=Vault(c);var orphan=BrowseSave(v,7);File.Delete(Manifest(v,orphan));
            var before=Tree(c.RootPath);
            var issues=Invoke<Array>("ScanIssues",c,v,42UL,CancellationToken.None);
            Check(issues.Length==6,"corrupt records hidden");
            var page=PageItems(HistoryPage(c,HistoryInventory(c,1),1,0));
            Check(page.Cast<object>().Count(r=>Property<string?>(r,"Error")!=null)==3,"payload errors removed from page");
            Check(Items(c).Count(i=>i.Entry==null)==2&&Tree(c.RootPath).SequenceEqual(before),"repair inspection mutated data");
            Check(SaveBrowse.RepairGuide.Contains("云端")&&SaveBrowse.RepairGuide.Contains("独立对局")&&SaveBrowse.RepairGuide.Contains("不要"),"unsafe guidance");
        });
        Test("linked payload refuses inspection without touching target",c=>{
            var e=BrowseSave(c);var file=FileAt(c,e,"native-run.save");var target=Path.Combine(c.RootPath,"external-copy");
            File.Move(file,target);File.CreateSymbolicLink(file,target);var bytes=File.ReadAllBytes(target);
            Fails<IOException>(()=>SaveBrowse.Preview(c,e));Check(File.ReadAllBytes(target).SequenceEqual(bytes),"linked target changed");
        });
        Test("content dedup across new revisions, independent manual/favorite copies and five autos",c=>{
            var e=BrowseSave(c);Backup(c,e);var v=Vault(c);var initial=v.List().Single();
            Backup(c,BrowseSave(c,9));e=c.Commit(e,c.ReadPayload(e));Backup(c,e);
            Check(v.List().Count==2&&v.List().Any(x=>x.Id==initial.Id),"same bytes new revision not deduplicated");
            Invoke("Toggle",v,initial);e=c.Commit(e,c.ReadPayload(e));Backup(c,e);
            var automatic=v.List().Single(x=>x.PayloadHash==e.PayloadHash&&x.Id!=initial.Id);
            var manual=Invoke<RunEntry>("ManualBackup",c,e,e);Invoke("Toggle",v,manual); // Unfavorite manual still never rotates.
            var originals=new[]{initial,manual}.ToDictionary(x=>x.Id,x=>Tree(Path.Combine(v.RootPath,x.Id)));
            for(int i=10;i<18;i++)Backup(c,BrowseSave(c,i));
            Check(v.List().Count(x=>Invoke<bool>("Automatic",v,x))==5,"auto limit");
            Check(originals.All(x=>Tree(Path.Combine(v.RootPath,x.Key)).SequenceEqual(x.Value)),"favorite/manual rotated");
            foreach(var copy in new[]{initial,manual}){
                var restored=Restore(c,copy);Check(restored.Id!=copy.Id&&c.ReadPayload(restored).SequenceEqual(v.ReadPayload(copy)),"independent restore");
            }
            Check(!v.List().Any(x=>x.Id==automatic.Id),"old automatic not rotated");
        });
        Active=false;
        try{
            Test("cancel is read-only; batch mark and durable undo preserve all original materials",c=>{
                var a=BrowseSave(c);var b=BrowseSave(c,2);var bytes=c.ReadPayload(a);var branchId=Guid.NewGuid().ToString("N");
                var sibling=c.Commit(a with {Id=branchId,SourceKey="crew:"+branchId+":"+a.SourceKey},bytes);
                Change(b,"Open");Backup(c,a);var v=Vault(c);Invoke("Toggle",v,v.List().Single());
                var before=Tree(c.RootPath);var batch=PrepareBatch(c,[a,b]);
                Check(Tree(c.RootPath).SequenceEqual(before)&&Invoke<string?>("LastOutcomeBatch",c)==null,"cancel/prepare wrote data");
                var id=ApplyBatch(c,batch);Check(State(a)=="Manual"&&State(b)=="Manual"&&State(sibling)=="Open","batch leaked branch identity");
                Catalog=new RunCatalog(c.RootPath);UndoBatch(Catalog,id);
                var after=Tree(c.RootPath).Where(x=>!x.StartsWith("crew-outcome-batches/",StringComparison.Ordinal)).ToArray();
                Check(before.SequenceEqual(after)&&Invoke<string?>("LastOutcomeBatch",Catalog)==null,"undo failed exact byte restoration");
                Fails<IOException>(()=>UndoBatch(Catalog,id));
            });
            Test("batch reopen and undo restore confirmed outcome rather than replacing with Manual",root=>{
                var e=Won(root);var c=Catalog;Change(e,"Victory");var original=File.ReadAllBytes(EndPath(c,e));
                var id=ApplyBatch(c,PrepareBatch(c,[e],true));Check(State(e)=="Open","reopen failed");
                UndoBatch(c,id);Check(File.ReadAllBytes(EndPath(c,e)).SequenceEqual(original)&&State(e)=="Victory","prior outcome lost");
            });
            foreach(var mutation in new[]{"rename","revision","note","owner","catalog","active"})Test("confirmation rejects changed "+mutation,c=>{
                var e=BrowseSave(c);var batch=PrepareBatch(c,[e]);
                switch(mutation){
                    case "rename":c.Rename(e.Id,"changed");break;
                    case "revision":c.Commit(e,c.ReadPayload(e));break;
                    case "note":Change(e,"Open");break;
                    case "owner":Settings.PlayerId=99;break;
                    case "catalog":Catalog=new RunCatalog(Path.Combine(c.RootPath,"other"));break;
                    case "active":Active=true;break;
                }
                var original=Tree(c.RootPath);
                try{Fails<IOException>(()=>ApplyBatch(c,batch));Check(Tree(c.RootPath).SequenceEqual(original),"stale confirmation wrote");}
                finally{Settings.PlayerId=42;Catalog=c;Active=false;}
            });
            Test("partial IO batch remains journaled and undoable after restart",c=>{
                var a=BrowseSave(c);var b=BrowseSave(c,2);var before=Tree(c.RootPath);var batch=PrepareBatch(c,[a,b]);
                endingWrites=0;failEndingWrite=2;
                try{Fails<IOException>(()=>ApplyBatch(c,batch));}finally{failEndingWrite=0;}
                var id=Invoke<string?>("LastOutcomeBatch",c);Check(id!=null&&State(a)=="Manual"&&State(b)=="Open","partial transaction not recoverable");
                Catalog=new RunCatalog(c.RootPath);UndoBatch(Catalog,id!);
                Check(Tree(c.RootPath).Where(x=>!x.StartsWith("crew-outcome-batches/",StringComparison.Ordinal)).SequenceEqual(before),"partial undo changed originals");
            });
            Test("undo preserves independent later marks, but owned renamed entries keep recovery journal",c=>{
                var a=BrowseSave(c);var b=BrowseSave(c,2);var id=ApplyBatch(c,PrepareBatch(c,[a,b]));Change(b,"Open");
                var independent=File.ReadAllBytes(EndPath(c,b));UndoBatch(c,id);
                Check(State(a)=="Open"&&File.ReadAllBytes(EndPath(c,b)).SequenceEqual(independent),"undo overwrote independent action");
                id=ApplyBatch(c,PrepareBatch(c,[a,b]));c.Rename(a.Id,"new name");var before=Tree(c.RootPath);
                Fails<IOException>(()=>UndoBatch(c,id));Check(Tree(c.RootPath).SequenceEqual(before),"undo overwrote owned renamed metadata");
            });
            Test("cached metadata changed before confirmation is refused without writing",c=>{
                var e=BrowseSave(c);c.Rename(e.Id,"renamed before click");var before=Tree(c.RootPath);
                Fails<IOException>(()=>PrepareBatch(c,[e]));Check(Tree(c.RootPath).SequenceEqual(before),"stale row prompted under wrong name");
            });
            Test("malformed note, duplicate IDs and oversized batches fail closed",c=>{
                var e=BrowseSave(c);Fails<IOException>(()=>PrepareBatch(c,[e,e]));Fails<IOException>(()=>PrepareBatch(c,Enumerable.Repeat(e,13).ToArray()));
                File.WriteAllText(EndPath(c,e),"{");var before=Tree(c.RootPath);Fails<JsonException>(()=>PrepareBatch(c,[e]));
                Check(Tree(c.RootPath).SequenceEqual(before),"invalid ending note overwritten");
            });
        }finally{Active=true;Settings.PlayerId=42;}
        SaveReviewTests();
        SaveRetirementTests();
        BackupPreviewTests();
        EndingTests();
        Console.WriteLine($"PASS saves-stage total {count}");
    }
}
