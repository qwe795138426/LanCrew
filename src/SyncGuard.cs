using HarmonyLib;
using System.Reflection;
using System.Text.Json;
namespace LanCrew;
public static partial class Plugin {
    static byte[] ReadSyncJson(string path) {
        var data=File.ReadAllBytes(path);
        return data.AsSpan().StartsWith(new byte[]{0xef,0xbb,0xbf}) ? data[3..] : data;
    }
    static readonly MethodInfo readFile=AccessTools.Method(typeof(File),nameof(File.ReadAllBytes),[typeof(string)]);
    static IEnumerable<CodeInstruction> SyncReads(IEnumerable<CodeInstruction> code) {
        foreach(var op in code){
            if(op.Calls(readFile))op.operand=AccessTools.Method(typeof(Plugin),nameof(ReadSyncJson));
            yield return op;
        }
    }
    static Exception? PanelError(Exception? error,Action<string> show) {
        if(error is not (JsonException or IOException or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException))return error;
        Console.Error.WriteLine("[LanCrew] Sync history: "+error);
        Guard(()=>show("无法读取上次同步或工坊记录，已保留原文件。请先检查记录再同步或还原。"));
        return null;
    }
    static Exception? PendingError(Exception? __exception,Action<string> __2)=>PanelError(__exception,__2);
    // ShowLastResult uses an exception filter unsupported by this Harmony build.
    static IEnumerable<CodeInstruction> WorkshopCall(IEnumerable<CodeInstruction> code){
        var original=AccessTools.Method(Mod("WorkshopOrganizationWorkflow"),"ShowLastResult");
        foreach(var op in code){
            if(op.Calls(original))op.operand=AccessTools.Method(typeof(Plugin),nameof(WorkshopStatus));
            yield return op;
        }
    }
    static bool workshopShown;
    static void WorkshopStatus(Action<string> show){
        if(workshopShown||!OperatingSystem.IsWindows())return;
        try{
            var root=Path.Combine(Prop<string>("ModSyncInventory","Storage"),"organization");
            if(!Directory.Exists(root))return;
            var latest=Directory.EnumerateFiles(root,"journal.json",SearchOption.AllDirectories).MaxBy(File.GetLastWriteTimeUtc);
            if(latest==null)return;
            using var doc=JsonDocument.Parse(ReadSyncJson(latest));
            string result=doc.RootElement.GetProperty("State").GetString() switch {
                "applied"=>"工坊目录整理完成，已保留备份。",
                "restored"=>"工坊目录结构已恢复。",
                "failed"=>"工坊目录整理失败："+doc.RootElement.GetProperty("Error").GetString(),
                _=>"工坊整理可能中断，请先检查记录。"};
            show(result+"\n记录："+latest);workshopShown=true;
        }catch(Exception ex){if(PanelError(ex,show)!=null)throw;}
    }
    static IEnumerable<Type> WorkflowTypes(Type type){
        yield return type;
        foreach(var child in type.GetNestedTypes(BindingFlags.NonPublic|BindingFlags.Public))
            foreach(var nested in WorkflowTypes(child))yield return nested;
    }
    static void InstallSyncGuard(){
        var patch=new Harmony("local.sts2.lancrew.sync");
        try {
            var sync=Mod("ModSyncWorkflow");var workshop=Mod("WorkshopOrganizationWorkflow");
            int sites=0;
            // Includes async MoveNext and compiler-generated restore predicates in the pinned build.
            foreach(var type in new[]{sync,workshop}.SelectMany(WorkflowTypes))
            foreach(var method in AccessTools.GetDeclaredMethods(type)) {
                if(method.Name=="ShowLastResult"||method.GetMethodBody()==null||method.ContainsGenericParameters)continue;
                int count=PatchProcessor.GetOriginalInstructions(method).Count(op=>op.Calls(readFile));
                if(count==0)continue;

                patch.Patch(method,transpiler:new HarmonyMethod(typeof(Plugin),nameof(SyncReads)));
                sites+=count;
            }
            patch.Patch(AccessTools.Method(sync,"ShowPending"),finalizer:new HarmonyMethod(typeof(Plugin),nameof(PendingError)));
            patch.Patch(Mod("LanPanel").GetConstructors(BindingFlags.NonPublic|BindingFlags.Instance).Single(),transpiler:new HarmonyMethod(typeof(Plugin),nameof(WorkshopCall)));
            Console.WriteLine($"[LanCrew] BOM compatibility: {sites} JSON reads");
        } catch(Exception ex) {Console.Error.WriteLine(ex);patch.UnpatchAll(patch.Id);throw;}
    }
}