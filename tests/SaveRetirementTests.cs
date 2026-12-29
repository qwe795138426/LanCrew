using HarmonyLib;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using System.Text.Json;
using System.Text.Json.Nodes;

static partial class Tests
{
    static bool RetirementCatalog(ref RunCatalog __result){__result=Catalog;return false;}
    static bool RetirementIdle()=>false;
    static void PutTree(string root,Dictionary<string,byte[]> files){
        foreach(var file in files){var path=Path.Combine(root,file.Key);Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllBytes(path,file.Value);}
    }
    static void SaveRetirementTests(){
        var lan=AccessTools.PropertyGetter(typeof(SaveLibrary),"Catalog");
        var idle=AccessTools.Method(typeof(RunStorage),"RequireIdle");
        Hooks.Patch(lan,prefix:new HarmonyMethod(typeof(Tests),nameof(RetirementCatalog)));
        Hooks.Patch(idle,prefix:new HarmonyMethod(typeof(Tests),nameof(RetirementIdle)));
        try{
            foreach(bool single in new[]{false,true})Test("review13: production "+(single?"historical solo catalog.Retire":"SaveLibrary.Delete")+" A preserves reappeared B and tombstone byte-for-byte",root=>{
                var c=Catalog=single?new RunCatalog(root.RootPath,RunKind.Solo):root;
                RunEntry Make(int floor){
                    if(!single)return BrowseSave(c,floor);
                    var json=JsonNode.Parse(Payload(floor))!;var players=json["players"]!.AsArray();players.RemoveAt(2);players.RemoveAt(1);
                    var bytes=JsonSerializer.SerializeToUtf8Bytes(json);
                    return c.Commit(new(){Kind=RunKind.Solo,Owner=42,Name="solo",PlayerCount=1,SourceKey=SourceKey(bytes),Slots=[new(){NativeId=1}]},bytes);
                }
                var a=Make(1);var b=Make(2);var folder=Path.Combine(c.RootPath,b.Id);var materials=ByteTree(folder);
                c.Retire(b.Id,b.Revision,"deleted");PutTree(folder,materials);
                File.WriteAllText(FileAt(c,b,"native-run.save"),"different recovered B payload");
                File.WriteAllText(Path.Combine(folder,"recovered-notes.txt"),"unrelated later material");
                var before=ByteTree(folder);var tombstone=Path.Combine(c.RootPath,"retired",b.Id+".json");var retired=File.ReadAllBytes(tombstone);
                // These files are synthetic sentinels, not the user's native slot.
                var main=Path.Combine(c.RootPath,"current_run.save");var backup=main+".backup";
                File.WriteAllText(main,"native-main-preserve");File.WriteAllText(backup,"native-backup-preserve");
                if(single){
                    var pair=ByteTree(c.RootPath);
                    SaveBrowser.Open(null!,true);
                    ExactTree(c.RootPath,pair,"retired solo UI route modified files");
                    // Keep the historical schema's scoped tombstone regression at the catalog layer.
                    c.Retire(a.Id,a.Revision,"deleted");
                }else SaveLibrary.Delete(a.Id,a.Revision);
                Check(!Directory.Exists(Path.Combine(c.RootPath,a.Id))&&c.IsRetired(a.Id,""),"confirmed A not deleted");
                ExactTree(folder,before,"unconfirmed B changed");Check(File.ReadAllBytes(tombstone).AsSpan().SequenceEqual(retired),"B tombstone changed");
                Check(File.ReadAllText(main)=="native-main-preserve"&&File.ReadAllText(backup)=="native-backup-preserve","working sentinels changed");
                var remaining=ByteTree(c.RootPath);
                Fails<IOException>(()=>c.RetryRetired());Fails<IOException>(()=>c.Retire(b.Id,b.Revision,"deleted"));
                ExactTree(c.RootPath,remaining,"retry swept recovered material");
                Console.WriteLine($"RETIRE production={(single?"historical solo catalog.Retire":"SaveLibrary.Delete")} confirmed=A removed=A recovered_B_files={before.Count} payload/extra/tombstone=byte-equal RetryRetired=no-delete");
            });
            Test("review13: complete JSON retired/A contains B; read, stage and deletion share repair gate",c=>{
                var a=BrowseSave(c);var b=BrowseSave(c,2);var payload=c.ReadPayload(a);
                Directory.CreateDirectory(Path.Combine(c.RootPath,"retired"));
                File.WriteAllBytes(Path.Combine(c.RootPath,"retired",a.Id+".json"),JsonSerializer.SerializeToUtf8Bytes(new RetiredRun(b.Id,a.SourceKey,"deleted",[a.PayloadHash])));
                var before=ByteTree(c.RootPath);
                Fails<InvalidDataException>(()=>c.InspectRetired());Fails<InvalidDataException>(()=>c.Read(a.Id));Fails<InvalidDataException>(()=>c.Read(b.Id));
                Fails<InvalidDataException>(()=>c.IsRetired(b.Id,""));Fails<InvalidDataException>(()=>c.Commit(a,payload));
                Fails<InvalidDataException>(()=>SaveLibrary.Delete(a.Id,a.Revision));Fails<InvalidDataException>(()=>c.RetryRetired());
                var rows=Invoke<IReadOnlyList<CatalogItem>>("BrowserEntries",c);
                Check(rows.Count==2&&rows.All(i=>i.Entry==null&&i.Error!.Contains("修复")),"mismatched tombstone left an actionable row");
                ExactTree(c.RootPath,before,"mismatched retirement modified files");
            });
            Test("review13: an unconfirmed existing directory cannot be retired by a source-only call",c=>{
                var e=BrowseSave(c);var before=ByteTree(c.RootPath);
                Fails<InvalidOperationException>(()=>c.Retire(e.Id,null,"deleted",e.SourceKey));ExactTree(c.RootPath,before,"null revision deleted directory");
            });
            Test("review13: native cleanup with confirmed A preserves retired B in main and backup",c=>{
                var a=BrowseSave(c);var bytesA=c.ReadPayload(a);var json=JsonNode.Parse(bytesA)!;json["start_time"]=98765;
                var bytesB=JsonSerializer.SerializeToUtf8Bytes(json);var b=c.Commit(a with {Id=Guid.NewGuid().ToString("N"),SourceKey=SourceKey(bytesB)},bytesB);
                c.Retire(a.Id,a.Revision,"ended");c.Retire(b.Id,b.Revision,"ended");
                var path=Path.Combine(c.RootPath,"current_run_mp.save");File.WriteAllBytes(path,bytesB);File.WriteAllBytes(path+".backup",bytesB);
                var before=ByteTree(c.RootPath);RunStorage.RemoveWorking(c,path,a.SourceKey);ExactTree(c.RootPath,before,"native B swept by A");
                File.WriteAllBytes(path,bytesA);RunStorage.RemoveWorking(c,path,a.SourceKey);
                Check(!File.Exists(path)&&File.ReadAllBytes(path+".backup").AsSpan().SequenceEqual(bytesB),"native cleanup not scoped per file");
            });
        }finally{
            Hooks.Unpatch(lan,AccessTools.Method(typeof(Tests),nameof(RetirementCatalog)));
            Hooks.Unpatch(idle,AccessTools.Method(typeof(Tests),nameof(RetirementIdle)));
        }
    }
}
