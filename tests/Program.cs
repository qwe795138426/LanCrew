using HarmonyLib;
using LanCrew;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;
using System.Text;
using System.Reflection;
using System.Text.Json;

static partial class Tests
{
    static readonly Type PluginType=typeof(Plugin);
    static T Invoke<T>(string name, params object?[] args) => (T)AccessTools.Method(PluginType,name).Invoke(null,args)!;
    static void Invoke(string name, params object?[] args) => Invoke<object?>(name,args);
    static void Check(bool ok, string message) { if(!ok)throw new Exception(message); }
    static void Fails<T>(Action act) where T:Exception {
        try { act(); } catch(Exception ex) when(ex.GetBaseException() is T) { return; }
        throw new Exception("Expected "+typeof(T).Name);
    }
    static byte[] Payload(int floor) => Encoding.UTF8.GetBytes($$"""
        {"platform_type":"none","game_mode":"standard","players":[{"net_id":1,"character_id":"CHARACTER.IRONCLAD"},{"net_id":2,"character_id":"CHARACTER.IRONCLAD"},{"net_id":3,"character_id":"CHARACTER.IRONCLAD"}],"start_time":1234,"rng":{"seed":"TESTSEED"},"save_time":{{floor}}}
        """);
    static string SourceKey(byte[] data){
        var run=(SerializableRun)Invoke<object>("Call","SaveLibrary","Decode",new object[]{data,false});
        return (string)Invoke<object>("Call","RunStorage","Key",new object[]{run});
    }
    static RunEntry Save(RunCatalog c, int floor=1,RunEntry? previous=null){
        var bytes=Payload(floor);
        var entry=previous??new RunEntry{Owner=42,GameVersion="v0.115.0",Name="Test",PlayerCount=3,Act=1,SourceKey=SourceKey(bytes),ModEnvironment=ModSyncRules.Digest("[]"u8.ToArray()),
            Slots=[new(){NativeId=1},new(){NativeId=2},new(){NativeId=3}]};
        return c.Commit(entry with {Floor=floor},bytes);
    }
    static RunCatalog Vault(RunCatalog c)=>Invoke<RunCatalog>("Vault",c);
    static void Backup(RunCatalog c,RunEntry e)=>Invoke("Backup",c,e,"重开");
    static string Manifest(RunCatalog c,RunEntry e)=>Path.Combine(c.RootPath,e.Id,"manifest.json");
    static string FileAt(RunCatalog c,RunEntry e,string file)=>Path.Combine(c.RootPath,e.Id,"revisions",e.Revision,file);
    static void ManifestAs(RunCatalog c,RunEntry e)=>File.WriteAllBytes(Manifest(c,e),JsonSerializer.SerializeToUtf8Bytes(e));
    static int count;
    static void Test(string name, Action<RunCatalog> action){
        var root=Directory.CreateTempSubdirectory("crew-tests-");
        try { Catalog=new RunCatalog(root.FullName);action(Catalog); Console.WriteLine("PASS "+name);count++; }
        finally { root.Delete(true); }
    }
    static readonly Harmony Hooks = new("local.crew.tests");
    static void Main(string[] args){
        if(args is ["--entry","frame-load"]) { FrameLoadTests();return; }
        if(args is ["--entry","save-performance"]) { SavePerformanceTests();return; }
        if(args is ["--saves-stage"] or ["--entry","saves-stage"]) { InstallRestartHarness();SaveStageTests();return; }
        if(args is ["--entry","view"]) { ViewTests();return; }
        if(args is ["--entry","sl"]) { SlSafetyTests();Console.WriteLine($"CASE-COUNT sl {count}");return; }
        if(args is ["--entry","sl-policy"]) { InstallRestartHarness();HookSaveBoundaries();Hooks.Patch(AccessTools.Method(typeof(RunCatalog),nameof(RunCatalog.ReadPayload)),transpiler:new HarmonyMethod(typeof(Tests),nameof(CountPayloadIo)));FirstHostReloadTests();ReloadTests();SlShortcutTests();Console.WriteLine($"CASE-COUNT sl-policy {count}");return; }
        if(args is ["--entry","sl-api"]) { SlApi();return; }
        if(args is ["--entry","slots"]) { SlotTests();return; }
        if(args is ["--entry","lease"]) { LeaseTests();return; }
        if(args is ["--entry","saves"]) { SaveTests();return; }
        if(args is ["--entry","recheck-edges"]) { Test("streamed recheck: handle bounds, growth and cancellation order", RecheckEdges.Run);return; }
        if(args is ["--entry","join-host"]) { InstallRestartHarness();RecoveryPreferenceTests();return; }
        if(args is ["--entry","recovery"]) { RecoveryTests();Console.WriteLine($"CASE-COUNT recovery {count}");return; }
        if(args is ["--entry","net"]) { NetworkDiagnosticsTests();return; }
        if(args is ["--entry","net-scheduling"]) { TransportSchedulingTests();return; }
        if(args is ["--entry","net-api"]) { NetworkApi();return; }
        if(args is ["--entry","faults"]) { NetworkFaults();return; }
        if(args is ["--entry","bench"]) { NetworkBench();NetworkBench();return; }
        if(args is ["--entry",var mode]) { EntryTests(mode); return; }
        InstallRestartHarness();
        Test("real catalog and snapshot", c=>{
            var parent=Save(c);
            TryRestart(c,parent,Fault.None,"Same");
            var copy=Vault(c).List().Single();
            Check(copy.Id==parent.Revision,"backup id");
        });
        bool catalogOnly=args is ["--catalog"];
        if(!catalogOnly)OperationTests();
        BackupTests();
        CompatibilityTests();
        CatalogTests();
        MixedTests();
        CompletionTests();
        BranchCompletionTests();
        OriginalCompletionTests();
        if(!catalogOnly){EndingTests();RuntimeTests();}
        if(args.Length==2)Test("0.8.18 assembly, manifest, embedded icons and license",_=>{
            Check(AssemblyName.GetAssemblyName(args[0]).Version==new Version(0,8,18,0),"assembly version");
            using var manifest=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(args[1],"..","LanCrew.json")));
            Check(manifest.RootElement.GetProperty("version").GetString()=="0.8.18","manifest version");
            Resources(args[0],args[1]);
        });
        Console.WriteLine($"PASS total {count}");
    }
}
