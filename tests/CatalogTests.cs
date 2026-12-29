using Sts2LanCoop.Core;
using System.Security.Cryptography;
using System.Text.Json;

static partial class Tests
{
    static string[] Tree(string directory)=>Directory.GetFiles(directory,"*",SearchOption.AllDirectories)
        .Select(path=>Path.GetRelativePath(directory,path)+" "+Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
        .Order(StringComparer.Ordinal).ToArray();
    static int Rows(RunCatalog c,int tab)=>Invoke<Array>("ScanHistory",c,42UL,tab,CancellationToken.None,HistoryPath).Length;
    static void CatalogTests(){
        CatalogConcurrencyTests();
        Test("native Commit reuses manifestless directory and Retire removes both revisions",c=>{
            var p=Save(c);Backup(c,p);var v=Vault(c);var old=v.Read(p.Revision);
            File.Delete(Manifest(v,old));
            var saved=v.Commit(old,c.ReadPayload(p));
            Check(saved.Revision!=old.Revision&&File.Exists(FileAt(v,old,"native-run.save"))&&File.Exists(FileAt(v,saved,"native-run.save")),"Commit no longer merges revisions");
            v.Retire(saved.Id,saved.Revision,"rotated");
            Check(!Directory.Exists(Path.Combine(v.RootPath,old.Id)),"native retirement did not remove directory");
        });
        Test("native Read and Inspect throw on null Slots and null slot",c=>{
            var e=Save(c);
            ManifestAs(c,e with {Slots=null!});
            Fails<ArgumentNullException>(()=>c.Read(e.Id));Fails<ArgumentNullException>(()=>c.Inspect());
            ManifestAs(c,e with {Slots=[null!]});
            Fails<NullReferenceException>(()=>c.Read(e.Id));Fails<NullReferenceException>(()=>c.Inspect());
            ManifestAs(c,e with {Revision=null!});
            Fails<NullReferenceException>(()=>c.Read(e.Id));Fails<NullReferenceException>(()=>c.Inspect());
        });
        Test("manifestless revisions unchanged after repair, reuse, restore and rotation",c=>{
            var p=Save(c);Backup(c,p);var v=Vault(c);var old=v.Read(p.Revision);
            var path=Path.Combine(v.RootPath,old.Id);
            File.Copy(Manifest(v,old),Path.Combine(path,"manifest.schema1.backup"));
            File.Delete(Manifest(v,old));
            File.WriteAllText(Path.Combine(path,"notes.txt"),"keep");
            var original=Tree(path);
            TryRestart(c,p,Fault.None,"Same");
            Check(writes==1&&Tree(path).SequenceEqual(original),"repair wrote to orphan directory");
            var saved=v.List().Single();
            Check(saved.Id!=old.Id&&validations.Any(e=>e.Id==saved.Id),"repair id or validation");
            Check(c.ReadPayload(Restore(c,saved)).SequenceEqual(c.ReadPayload(p)),"repair not restorable");
            Backup(c,Save(c,2));TryRestart(c,p,Fault.None,"Random");
            Check(writes==0&&validations.Any(e=>e.Id==saved.Id),"repair not reused");
            for(int i=3;i<=9;i++)Backup(c,Save(c,i));
            Check(v.List().Select(e=>e.Floor).Order().SequenceEqual(Enumerable.Range(5,5)),"five healthy copies not kept");
            Check(Tree(path).SequenceEqual(original),"rotation altered orphan directory");
        });
        Test("failed orphan repair preserves revisions and blocks exit",c=>{
            var p=Save(c);Backup(c,p);var v=Vault(c);var old=v.Read(p.Revision);
            File.Delete(Manifest(v,old));
            var path=Path.Combine(v.RootPath,old.Id);var original=Tree(path);
            TryRestart(c,p,Fault.BlockWrite,"Same");
            TryRestart(c,p,Fault.CorruptNew,"Random");
            TryRestart(c,p,Fault.None,"Same");
            Check(writes==1&&Tree(path).SequenceEqual(original),"failed repairs changed orphan or prevented retry");
        });
        Test("retiring a backup cannot sweep a different directory with pending retirement",c=>{
            var p=Save(c);Backup(c,p);var v=Vault(c);var old=v.Read(p.Revision);
            v.Retire(old.Id,old.Revision,"deleted");
            var path=Path.Combine(v.RootPath,old.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(FileAt(v,old,"native-run.save"))!);
            File.WriteAllBytes(FileAt(v,old,"native-run.save"),c.ReadPayload(p));
            var original=Tree(path);
            Backup(c,p);var copy=v.List().Single();
            Check(copy.Id!=old.Id,"retired id reused");
            Fails<IOException>(()=>Invoke("DeleteBackup",c,copy,42UL));
            for(int floor=2;floor<=6;floor++)Backup(c,Save(c,floor));
            Check(v.List().Count==6&&Tree(path).SequenceEqual(original),"pending directory was swept");
        });
        Test("bad manifests isolated in defaults, ending detection, floors, backup and restore",root=>{
            var win=Won(root);var c=Catalog;var parent=Save(c);var v=Vault(c);
            Backup(c,parent);var broken=v.Read(parent.Revision);
            ManifestAs(v,broken with {Slots=null!});
            var bad=Save(c,2);ManifestAs(c,bad with {Slots=[null!]});Bom(Manifest(c,bad));
            var other=Save(c,3);ManifestAs(c,other with {Slots=null!});
            var truncated=Save(c,4);File.WriteAllText(Manifest(c,truncated),"{");
            var invalid=Save(c,5);ManifestAs(c,invalid with {Revision=null!});
            var missingKey=Save(c,6);ManifestAs(c,missingKey with {SourceKey=null!});
            var b=Save(v,7);ManifestAs(v,b with {Slots=[null!]});
            var damaged=new[]{(c,bad),(c,other),(c,truncated),(c,invalid),(c,missingKey),(v,broken),(v,b)}
                .Select(pair=>Path.Combine(pair.Item1.RootPath,pair.Item2.Id)).ToDictionary(path=>path,Tree);
            Check(Recent().Single().Id==parent.Id&&Rows(c,0)==1&&Rows(c,4)==1&&Rows(c,1)==2,"main catalog scan");
            var visible=Browser();
            Check(visible.Single(i=>i.Entry!=null).Id==parent.Id&&visible.Count(i=>i.Entry==null&&i.Error!=null)==5,"browser lost error rows");
            Check(Invoke<bool>("Archived",c,win)&&WaitEnd(win).GetAwaiter().GetResult(),"valid victory not recognized");
            TryRestart(c,parent,Fault.None,"Random");
            var saved=Invoke<IReadOnlyList<CatalogItem>>("InspectCatalog",v).Single(i=>i.Entry!=null).Entry!;
            Check(writes==1&&saved.Id!=broken.Id&&Rows(v,2)==1,"backup scan or repair");
            Check(c.ReadPayload(Restore(c,saved)).SequenceEqual(c.ReadPayload(parent)),"manual restore");
            for(int floor=10;floor<=16;floor++)Backup(c,Save(c,floor));
            Check(Rows(v,2)==5,"corrupt manifests blocked rotation");
            Check(damaged.All(pair=>Tree(pair.Key).SequenceEqual(pair.Value)),"corrupt files changed");
        });
        Test("retirement faults and catalog root failures propagate",c=>{
            var p=Save(c);Backup(c,p);var v=Vault(c);var copy=v.Read(p.Revision);
            foreach(var db in new[]{v,c}){
                var retired=Directory.CreateDirectory(Path.Combine(db.RootPath,"retired"));
                var path=Path.Combine(retired.FullName,Guid.NewGuid().ToString("N")+".json");
                File.WriteAllText(path,"{");
                var original=Tree(c.RootPath);
                Fails<JsonException>(()=>Invoke("InspectCatalog",db));
                Fails<JsonException>(()=>Backup(c,p));Fails<JsonException>(()=>Restore(c,copy));
                Check(Tree(c.RootPath).SequenceEqual(original),"bad retirement allowed a write");
                File.Delete(path);
            }
            var file=Path.Combine(c.RootPath,"not-a-directory");File.WriteAllText(file,"x");
            Fails<IOException>(()=>Invoke("InspectCatalog",new RunCatalog(file)));
        });
    }
}
