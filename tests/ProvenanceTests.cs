using HarmonyLib;
using System.Text.Json.Nodes;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static void PublishMods(params SyncMod[] mods) => ModSyncInventory.Saves.Publish(ModSyncInventory.Saves.Begin(),mods);
    static bool NoGameScan()=>false;
    static void ProvenanceTests()
    {
        Hooks.Patch(AccessTools.Method(typeof(ModSyncInventory),"CaptureStartup"),prefix:new HarmonyMethod(typeof(Tests),nameof(NoGameScan)));
        static RunEntry Derived(RunCatalog catalog,RunEntry item,RunEntry source)
        {
            var read=new RunCatalog(catalog.RootPath).Read(item.Id);
            RunStorage.ValidateEnvironment(read);
            Check(RunCatalog.SameEnvironment(read,source) && read.PayloadHash==source.PayloadHash,"derived environment");
            var summary=RunCatalog.ParseMetadata(File.ReadAllBytes(FileAt(catalog,read,"summary.json")));
            Check(RunCatalog.SameRevision(read,summary),"summary differs from manifest");
            _=catalog.ReadPayload(read);
            var preview=SaveBrowse.Preview(catalog,read);
            Check(!string.IsNullOrWhiteSpace(preview.Characters),"derived copy cannot be previewed");
            Console.WriteLine($"PROVENANCE schema={read.Schema} pre_profile={read.PreProfile} production_preview=true payload_preserved=true");
            return read;
        }
        static bool Exercise(RunCatalog c,RunEntry e)
        {
            var v=Vault(c);
            File.WriteAllBytes(WorkingPath,c.ReadPayload(e));
            Check(Import()?.Revision==e.Revision,"import failed");
            Backup(c,e);
            var auto=Derived(v,v.Read(e.Revision),e);
            var manual=Derived(v,Invoke<RunEntry>("ManualBackup",c,e,e),e);
            Check(Invoke<bool>("Favorite",v,manual),"manual not pinned");
            foreach(var copy in new[]{auto,manual}) Derived(c,Invoke<RunEntry>("Restore",c,copy,e.Owner),e);
            var past=Floors(c,e).FirstOrDefault(p=>p.Revision!=e.Revision);
            if(past==null)return false;
            Derived(v,Invoke<RunEntry>("ManualBackup",c,e,past),past);
            Derived(c,Invoke<RunEntry>("Branch",c,e,past.Revision),past);
            return true;
        }
        Test("schema 1 on disk through auto/manual backup, restore, branch and import",root=>{
            var c=Scoped(root);var first=Save(c);var latest=Save(c,2,first);
            foreach(var path in new[]{Manifest(c,latest),FileAt(c,latest,"summary.json"),FileAt(c,first,"summary.json")}){
                var doc=JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();doc["Schema"]=1;
                doc.Remove("ModEnvironment");doc.Remove("ModProfile");
                foreach(var slot in doc["Slots"]!.AsArray())slot!["Character"]="IRONCLAD";
                File.WriteAllText(path,doc.ToJsonString());
            }
            var e=c.Read(latest.Id);
            Check(e.PreProfile && SaveBrowse.Preview(c,e).Characters=="IRONCLAD / IRONCLAD / IRONCLAD" && Exercise(c,e),"missing legacy evidence, character preview or floor");
            Fails<InvalidDataException>(()=>c.Commit(e,Payload(3)));
            var v=Vault(c);var copy=v.Read(e.Revision);
            ManifestAs(v,copy);
            Fails<InvalidOperationException>(()=>RunStorage.ValidateEnvironment(v.Read(copy.Id)));
            Backup(c,e);
            Check(v.List().Count(b=>b.PreProfile && b.PayloadHash==e.PayloadHash)==2,"invalid copy reused");
            PublishMods(TestCore,TestCore with {Id="Gameplay", Gameplay=true});
            Fails<InvalidOperationException>(()=>Import());
            PublishMods(TestCore);
            Check(Import()!=null,"retry failed");
        });
        Test("unknown empty environment stays unknown, real cache failure and retry",root=>{
            var c=Scoped(root);var initial=Save(c);var e=Save(c,2,initial);
            ManifestAs(c,e with {Schema=1,ModEnvironment=""});
            e=c.Read(e.Id);File.WriteAllBytes(WorkingPath,c.ReadPayload(e));
            Fails<InvalidOperationException>(()=>Import());
            Backup(c,e);var saved=Vault(c).Read(e.Revision);var restored=Restore(c,saved);
            foreach(var item in new[]{e,saved,c.Read(restored.Id)})Fails<InvalidOperationException>(()=>RunStorage.ValidateEnvironment(item));
            var other=Save(c,3);File.WriteAllBytes(WorkingPath,c.ReadPayload(other));
            var env=ModSyncInventory.Saves;
            var snapshot=AccessTools.Field(typeof(SaveEnvironmentCache),"current").GetValue(env)!;
            AccessTools.PropertySetter(snapshot.GetType(),"At").Invoke(snapshot,[Environment.TickCount64-SaveEnvironmentCache.Lifetime]);
            RunStorage.ValidateEnvironment(other);Check(Import()?.Revision==other.Revision,"expired preview broke backing evidence");
            var late=env.Begin();RunStorage.ValidateEnvironment(other);
            PublishMods(TestCore with {Unavailable="failed"});env.Publish(late,[TestCore]);Fails<IOException>(()=>Import());
            PublishMods(TestCore);Check(Import()?.Revision==other.Revision,"retry failed");
            var rule=TestCore with {Id="Rules",Gameplay=true,Dependencies=[new("Base","")]};
            var dependency=TestCore with {Id="Base"};PublishMods(TestCore,rule,dependency);
            ManifestAs(c,env.Stamp(other,null));PublishMods(TestCore,rule,dependency with {Fingerprint="changed"});
            Fails<InvalidOperationException>(()=>Import());PublishMods(TestCore);Fails<InvalidOperationException>(()=>Import());
            PublishMods(TestCore,rule,dependency);Check(Import()?.Revision==other.Revision,"dependency retry");
            PublishMods(TestCore);
        });
        if(!Directory.Exists("history-copy"))return;
        Test("site payloads, archive and floor round trips",root=>{
            int runs=0,branches=0;
            Scoped(root);
            foreach(var path in Directory.GetDirectories("history-copy")){
                var c=Catalog=new RunCatalog(path);var e=c.List().Single();
                var mods=e.ModProfile.Where(m=>m.Id is not ("LanCrew" or "sts2_lan_coop" or "Sts2LanLinux")).Append(TestCore);
                PublishMods(mods.ToArray());
                if(Exercise(c,e))branches++;
                runs++;
            }
            Check(runs>0 && branches>0,"no historical floors");
            Console.WriteLine($"site verified runs={runs} branches={branches}");
            PublishMods(TestCore);
        });
    }
}
