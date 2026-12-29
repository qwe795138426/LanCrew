using HarmonyLib;
using Sts2LanCoop.Core;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;

static partial class Tests
{
    static RunEntry[] Floors(RunCatalog c,RunEntry e)=>Invoke<IEnumerable<RunEntry>>("Floors",c,e).ToArray();
    static RunEntry Restore(RunCatalog c,RunEntry e)=>Invoke<RunEntry>("Restore",c,e,42UL);
    static void Bom(string path)=>File.WriteAllBytes(path,[..Encoding.UTF8.Preamble,..File.ReadAllBytes(path)]);
    static void CompatibilityTests(){
        Test("branch key retained on save, foreign source rejected",c=>{
            var first=Save(c);var current=Save(c,2,first);
            var fork=Invoke<RunEntry>("Branch",c,current,first.Revision);
            Check(fork.Id!=current.Id&&fork.SourceKey=="crew:"+fork.Id+":"+first.SourceKey,"branch identity");
            Check(c.ReadPayload(fork).SequenceEqual(Payload(1)),"wrong floor");
            Check(c.ReadPayload(current).SequenceEqual(Payload(2)),"parent changed");
            Check(Vault(c).ReadPayload(Vault(c).Read(current.Revision)).SequenceEqual(Payload(2)),"current not backed up");
            var updated=Save(c,3,fork with {SourceKey=first.SourceKey});
            Check(updated.SourceKey==fork.SourceKey,"lost branch namespace");
            ActiveEntry=updated;
            foreach(var entry in new[]{updated,current}){
                object?[] args=[entry,first.SourceKey,false];
                Check(!Invoke<bool>("MatchBranch",args) && (bool)args[2]! == (entry.Id==fork.Id),"matched other branch");
            }
            Fails<InvalidDataException>(()=>Save(c,4,updated with {SourceKey="foreign"}));
            Check(c.Read(fork.Id).Revision==updated.Revision,"changed foreign source");
            Fails<IOException>(()=>Invoke("Branch",c,first,current.Revision));
        });
        Test("floor pinning, latest per floor and 12 floor limit",c=>{
            var e=Save(c);
            for(int i=2;i<=14;i++)e=Save(c,i,e);
            var previous=e;e=Save(c,14,e);
            c.Prune(e);
            var points=Floors(c,e);
            Check(points.Length==12&&points.Select(p=>p.Floor).SequenceEqual(Enumerable.Range(3,12).Reverse()),"floor selection");
            Check(points[0].Revision==e.Revision&&points.All(p=>p.Revision!=previous.Revision),"duplicate floor");
        });
        Test("floor corruption, summary cache invalidation and BOM",c=>{
            var first=Save(c);var current=Save(c,2,first);
            var summary=FileAt(c,first,"summary.json");Bom(summary);
            Check(Floors(c,current).Length==2,"summary BOM");
            var bytes=File.ReadAllBytes(summary);var time=File.GetLastWriteTimeUtc(summary);
            var tampered=Encoding.UTF8.GetString(bytes).Replace(first.SourceKey,new string('X',first.SourceKey.Length));
            File.WriteAllBytes(summary,Encoding.UTF8.GetBytes(tampered));File.SetLastWriteTimeUtc(summary,time);
            Check(new FileInfo(summary).Length==bytes.Length&&Floors(c,current).Length==1,"stale summary");
            File.WriteAllText(summary,"{");Check(Floors(c,current).Length==1,"bad summary used");
            File.WriteAllBytes(summary,bytes);
            File.WriteAllText(FileAt(c,first,"native-run.save"),"invalid");
            Fails<IOException>(()=>Invoke("Branch",c,current,first.Revision));
            Check(c.List().Count==1&&Vault(c).List().Count==0,"bad floor copied");
        });
        Test("restore creates independent run, preserves original and favorite", c=>{
            var e=Save(c);Backup(c,e);var v=Vault(c);var saved=v.List().Single();
            Invoke("Toggle",v,saved);
            var restored=Restore(c,saved);
            Check(restored.Id!=e.Id&&restored.Id!=saved.Id&&restored.SourceKey=="crew:"+restored.Id+":"+e.SourceKey,"restore identity");
            Check(c.ReadPayload(restored).SequenceEqual(c.ReadPayload(e))&&Invoke<bool>("Favorite",v,saved),"restore altered bytes");
            Fails<IOException>(()=>Invoke("Restore",c,saved,88UL));
            Fails<IOException>(()=>Restore(c,saved with {Revision=Guid.NewGuid().ToString("N")}));
            ManifestAs(v,WrongGuest(saved));Fails<IOException>(()=>Restore(c,saved));
            ManifestAs(v,saved with {SourceKey="foreign"});Fails<IOException>(()=>Restore(c,saved));
            Check(c.List().Count==2,"invalid restore succeeded");
        });
        Test("BOM metadata, schema backup, retired record and raw payload hash", c=>{
            var e=Save(c);var manifest=Manifest(c,e);Bom(manifest);
            Check(c.Read(e.Id).Revision==e.Revision,"manifest BOM");
            var schema=Path.Combine(c.RootPath,e.Id,"manifest.schema1.backup");
            File.Copy(manifest,schema);c.Prune(e);
            var payload=FileAt(c,e,"native-run.save");Bom(payload);
            Fails<InvalidDataException>(()=>c.ReadPayload(e));
            Check(File.ReadAllBytes(payload).AsSpan().StartsWith(Encoding.UTF8.Preamble),"payload changed");
            var another=Save(c,2);c.Retire(another.Id,another.Revision,"test");
            var record=Path.Combine(c.RootPath,"retired",another.Id+".json");Bom(record);
            Check(c.IsRetired(another.Id,"")&&!c.IsRetired(e.Id,""),"retirement BOM");
            File.WriteAllText(record,"{");Fails<JsonException>(()=>c.IsRetired(e.Id,""));
            Check(File.ReadAllText(record)=="{","damaged record changed");
        });
        Test("sync BOM, damaged metadata and error handling", c=>{
            string file=Path.Combine(c.RootPath,"sync.json");
            File.WriteAllText(file,"{\"version\":\"v0.115.0\",\"commit\":\"5b7e59a8\"}",new UTF8Encoding(true));
            Check(Invoke<bool>("CheckBuild",file),"BOM JSON");
            File.WriteAllText(file,"{",new UTF8Encoding(true));
            Fails<JsonException>(()=>Invoke("CheckBuild",file));
            string? warning=null;Action<string> capture=s=>warning=s;
            Check(Invoke<Exception?>("PanelError",new JsonException("expected test failure"),capture)==null&&warning!.Contains("保留原文件"),"missing warning");
            var unexpected=new Exception("test");
            Check(ReferenceEquals(Invoke<Exception?>("PanelError",unexpected,capture),unexpected),"unexpected error swallowed");
            Check(File.ReadAllText(file)=="{","sync metadata altered");
        });
    }
    static void Resources(string official,string icons){
        var reference=new AssemblyLoadContext("reference",isCollectible:true);
        try{
            var original=reference.LoadFromAssemblyPath(Path.GetFullPath(official));
            var rebuilt=PluginType.Assembly;
            var files=Directory.GetFiles(icons).ToDictionary(f=>"LanCrew.icons."+Path.GetFileName(f));
            Check(files.Count==20&&files.ContainsKey("LanCrew.icons.LICENSE"),"missing icons or license");
            foreach(var assembly in new[]{original,rebuilt}){
                Check(files.Keys.ToHashSet().SetEquals(assembly.GetManifestResourceNames()),"resource names");
                foreach(var (name,path) in files){
                    using var stream=assembly.GetManifestResourceStream(name)!;
                    using var buffer=new MemoryStream();stream.CopyTo(buffer);
                    Check(buffer.ToArray().SequenceEqual(File.ReadAllBytes(path)),"resource mismatch "+name);
                }
            }
        }finally{reference.Unload();}
    }
}
