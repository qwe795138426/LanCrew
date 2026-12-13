using HarmonyLib;
using System.Reflection;
using System.Text;
static class SyncTest {
    static string storage="";
    static string Root()=>storage;
    static string Allowed()=>null;
    static IEnumerable<CodeInstruction> Local(IEnumerable<CodeInstruction> code){
        foreach(var op in code){
            if(op.operand is MethodInfo method && method.Name is "get_Storage" or "get_ModSyncBlockReason")
                op.operand=AccessTools.Method(typeof(SyncTest),method.Name=="get_Storage"?nameof(Root):nameof(Allowed));
            yield return op;
        }
    }
    public static void Run(MethodInfo show,string root){
        storage=root;
        var patch=new Harmony("crew.test.local");
        patch.Patch(show,transpiler:new HarmonyMethod(typeof(SyncTest),nameof(Local)));
        try{
            string path=Path.Combine(Directory.CreateDirectory(Path.Combine(root,"transactions","test")).FullName,"journal.json");
            foreach(var raw in new[]{"{\"State\":\"applied\"}","\uFEFF{\"State\":\"applied\"}","{", "{}", "\uFEFF{\"State\":\"failed\",\"Error\":\"fixture\"}"}){
                string status="";var bytes=Encoding.UTF8.GetBytes(raw);File.WriteAllBytes(path,bytes);
                show.Invoke(null,[null,(Action<string>)(_=>{}),(Action<string>)(msg=>status=msg)]);
                if(!File.ReadAllBytes(path).SequenceEqual(bytes)|| (raw.Contains("applied")?status!="":raw.Contains("fixture")?!status.Contains("fixture"):!status.Contains("无法读取")))throw new Exception("Unexpected journal status: "+status);
            }
            Console.WriteLine("PASS: ShowPending BOM, plain, malformed, missing state, failed, unchanged bytes");
        }finally{patch.UnpatchAll(patch.Id);}
    }
}