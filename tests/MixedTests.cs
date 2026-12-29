using HarmonyLib;
using Sts2LanCoop.Core;
using System.Reflection;
using System.Text.Json;

static partial class Tests
{
    // The native importer still decodes, hashes, consults retirement and resolves both matches.
    // Redirect only the game/engine paths so it cannot touch the installed profile.
    static UntrustedRunKeys TemporaryKeys=>new(Path.Combine(Catalog.RootPath,"untrusted"));
    static IEnumerable<CodeInstruction> ImportPaths(IEnumerable<CodeInstruction> code){
        var library=Invoke<Type>("Mod","SaveLibrary");var trust=Invoke<Type>("Mod","RunStateTrust");
        int sites=0;
        foreach(var op in code){
            if(op.operand is MethodInfo method){
                if(method.DeclaringType==library && method.Name is "get_WorkingPath" or "get_Catalog"){
                    op.operand=AccessTools.PropertyGetter(typeof(Tests),method.Name[4..]);sites++;
                }else if(method.DeclaringType==trust&&method.Name=="get_Keys"){
                    op.operand=AccessTools.PropertyGetter(typeof(Tests),nameof(TemporaryKeys));sites++;
                }
            }
            yield return op;
        }
        Check(sites==5,"unexpected importer path accesses");
    }
    static RunEntry? Import()=>Invoke<RunEntry?>("Call","SaveLibrary","ImportWorking",Array.Empty<object>());
    static void MixBroken(RunCatalog db){
        var one=Save(db,70);ManifestAs(db,one with {Slots=null!});
        var two=Save(db,71);ManifestAs(db,two with {Slots=[null!]});Bom(Manifest(db,two));
        var three=Save(db,72);File.WriteAllText(Manifest(db,three),"{");
    }
    static void MixedTests(){
        Test("integrated working save import isolates an unrelated bad manifest",root=>{
            Hooks.Patch(AccessTools.Method(Invoke<Type>("Mod","SaveLibrary"),"ImportWorking"),transpiler:new HarmonyMethod(typeof(Tests),nameof(ImportPaths)));
            var c=Scoped(root);var e=Save(c);File.WriteAllBytes(WorkingPath,c.ReadPayload(e));
            var bad=Save(c,2);ManifestAs(c,bad with {Slots=null!});
            Fails<ArgumentNullException>(()=>c.Inspect());
            Check(Import()?.Id==e.Id,"valid imported save blocked");
        });
        Test("mixed working save, archived dedup, source dedup, trust and retirement",root=>{
            var c=Scoped(root);var e=Save(c);Change(e,"Manual");MixBroken(c);
            File.WriteAllBytes(WorkingPath,c.ReadPayload(e));var before=Tree(c.RootPath);
            Check(Import()?.Id==e.Id&&Recent().Length==0,"archived working save re-imported");
            File.Delete(WorkingPath);File.WriteAllBytes(WorkingPath+".backup",Payload(5));
            Check(Import()?.Id==e.Id&&Tree(c.RootPath).SequenceEqual(before),"source dedup bypassed");
            TemporaryKeys.Mark(e.SourceKey);Check(Import()==null,"untrusted run imported");
            Directory.Delete(Path.Combine(c.RootPath,"untrusted"),true);
            c.Retire(e.Id,e.Revision,"abandoned");Check(Import()==null&&Recent().Length==0,"retired run imported");
            var path=Path.Combine(c.RootPath,"retired",e.Id+".json");File.WriteAllText(path,"{");
            Fails<JsonException>(()=>Import());
        });
        Test("damaged sibling branch with readable source keeps the outcome uncertain",root=>{
            var e=Won(root);var c=Catalog;var id=Guid.NewGuid().ToString("N");
            var fork=c.Commit(e with {Id=id,SourceKey="crew:"+id+":"+e.SourceKey},c.ReadPayload(e));
            ManifestAs(c,fork with {Slots=null!});Bom(Manifest(c,fork));var original=Tree(c.RootPath);
            Check(Recent().Single().Id==e.Id&&RecoveryFor(e)?.Id==e.Id,"ambiguous sibling ignored");
            Check(Tree(c.RootPath).SequenceEqual(original),"damaged branch modified");
        });
    }
}
