using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;

public class InertHost : DispatchProxy
{
    public int Subscriptions,Disconnects;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args){
        switch(targetMethod?.Name){
            case "add_ClientDisconnected":Subscriptions++;return null;
            case "remove_ClientDisconnected":Subscriptions--;return null;
            case "Disconnect":Disconnects++;return null;
            default: throw new Exception("Unexpected network call "+targetMethod?.Name);
        }
    }
}

static partial class Tests
{
    // Only replace game boundaries in the test process. Decide, RequireCurrent, Backup,
    // ValidateSnapshot, LAN decoding, source keys and disk reads/writes execute normally.
    static RunCatalog Catalog { get; set; } = null!;
    static RunEntry ActiveEntry { get; set; } = null!;
    static bool Active { get; set; } = true;
    static bool Pending { get; set; }
    static string WorkingPath { get; set; } = "";
    static bool Trusted { get; set; } = true;
    static int Completed { get; set; }
    static int starts;
    static bool approvedDiverged;
    static bool timeout;
    static Task<bool>? answer;
    static Task? reload;
    static Task StartApproved(string ending,VerifiedSave point,Action? checkPeer,bool allowDiverged){
        checkPeer?.Invoke();
        point.RequireCurrent(Catalog,ActiveEntry,0,default);
        starts++;approvedDiverged=allowDiverged;
        return reload??Succeed();
        static Task Succeed(){Completed++;return Task.CompletedTask;}
    }
    static LanSettings Settings { get; } = new(){PlayerId=42};
    static int exits, hosts, confirms, writes;
    static string? notice;
    static readonly List<RunEntry> validations=[];
    enum Fault { None, CorruptNew, BlockWrite }
    static Fault fault;
    static Task<VerifiedSave> EnsureSaved(bool _,CancellationToken stop) => VerifiedSave.Read(Catalog,ActiveEntry,0,stop);
    static bool TestVersion(ref string __result){__result="v0.115.0";return false;}
    static Task<bool> Confirm(object? owner,string title,string text,string button,string key){
        confirms++;return answer??Task.FromResult(true);
    }
    static void Notice(object? owner,string title,string message) => notice=message;
    static Task Host(object? menu,string? name,RunEntry? entry){
        hosts++;
        return Task.CompletedTask;
    }
    // This harness has no native peers. A separate real-service fixture exercises the entire notice/receipt protocol.
    static TaskCompletionSource<RoomDeparture.Delivery>? deliveryGate;static int notifyCalls;static bool announcedRestart;
    static Task<RoomDeparture.Delivery> DeliveredNotice(INetHostGameService expected,bool restart,CancellationToken stop){
        stop.ThrowIfCancellationRequested();announcedRestart=restart;Interlocked.Increment(ref notifyCalls);return deliveryGate?.Task??Task.FromResult(new RoomDeparture.Delivery(null!,new(){Request=Guid.NewGuid().ToString("N")},[]));
    }
    static bool EmptyReceipts(RoomDeparture.Delivery notice)=>true;
    static bool LiveGame()=>true;
    static Task StopAtExit(NGame? game){ exits++;if(timeout)return Task.FromException(new TimeoutException());throw new IOException("TEST_EXIT"); }
    static Task? NoPendingSave(SaveManager? manager)=>null;
    static bool Valid(ref bool __result){ __result=true;return false; }
    static void TrackValidation(RunEntry __0)=>validations.Add(__0);
    static bool IsTestVault(RunCatalog c) => c.RootPath==Path.Combine(Catalog.RootPath,"crew-backups");
    static void BeforeWrite(RunCatalog __instance,RunEntry __0){
        if(!IsTestVault(__instance))return;
        writes++;
        if(fault==Fault.BlockWrite){
            // A normal file in place of the revisions directory forces an actual disk error.
            var dir=Directory.CreateDirectory(Path.Combine(__instance.RootPath,__0.Id));
            File.WriteAllText(Path.Combine(dir.FullName,"revisions"),"blocked");
        }
    }
    static RunEntry WrongGuest(RunEntry e)=>e with {Slots=[new(){NativeId=1},new(){NativeId=2},new(){NativeId=999}]};
    static void AfterWrite(RunCatalog __instance,RunEntry __result){
        if(IsTestVault(__instance)&&fault==Fault.CorruptNew)ManifestAs(__instance,WrongGuest(__result));
    }
    static IEnumerable<CodeInstruction> GameBoundaries(IEnumerable<CodeInstruction> code){
        int replacements=0;
        foreach(var op in code){
            if(op.operand is MethodInfo m){
                if(m.Name=="get_Instance" && (m.DeclaringType==typeof(NGame)||m.DeclaringType==typeof(SaveManager))){
                    op.opcode=OpCodes.Ldnull;op.operand=null;replacements++;
                }else if(m.DeclaringType==typeof(SaveManager)&&m.Name=="get_CurrentRunSaveTask"){
                    op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(NoPendingSave));replacements++;
                }else if(m.DeclaringType==typeof(RoomDeparture)&&m.Name=="Notify"){
                    op.operand=AccessTools.Method(typeof(Tests),nameof(DeliveredNotice));replacements++;
                }else if(m.DeclaringType==typeof(RoomDeparture.Delivery)&&m.Name=="get_Delivered"){
                    op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(EmptyReceipts));replacements++;
                }else if(m.DeclaringType==PluginType&&m.Name=="StillSafeToExit"){
                    op.operand=AccessTools.Method(typeof(Tests),nameof(LiveGame));replacements++;
                }else if(m.DeclaringType==typeof(NGame)&&m.Name=="ReturnToMainMenu"){
                    op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(StopAtExit));replacements++;
                }
            }
            yield return op;
        }
        Check(replacements==7,"unexpected Decide game boundaries");
    }
    static bool TestActive(ref bool __result){__result=Active;return false;}
    static bool TestSettings(ref LanSettings __result){__result=Settings;return false;}
    static bool TestCatalog(ref RunCatalog __result){__result=Catalog;return false;}
    static void InstallRestartHarness(){
        var properties=(ConcurrentDictionary<(string,string),PropertyInfo>)AccessTools.Field(PluginType,"properties").GetValue(null)!;
        foreach(var key in new[]{("SaveLibrary","Catalog"),("SaveLibrary","ActiveEntry"),("RunStateTrust","Trusted"),("LanSession","Active"),("LanSession","Settings"),("SaveLibrary","WorkingPath"),("RunEndFlow","Pending"),("QuickReload","Completed")})
            properties[key]=AccessTools.Property(typeof(Tests),key.Item2);
        var methods=(ConcurrentDictionary<(string,string),MethodInfo>)AccessTools.Field(PluginType,"methods").GetValue(null)!;
        foreach(var key in new[]{("SaveLibrary","EnsureSaved"),("NativeUi","Confirm"),("NativeUi","Notice"),("LanSession","Host"),("QuickReload","StartApproved")})
            methods[key]=AccessTools.Method(typeof(Tests),key.Item2);
        AccessTools.Field(PluginType,"watched").SetValue(null,DispatchProxy.Create<INetHostGameService,InertHost>());
        HarmonyMethod Hook(string method)=>new(typeof(Tests),method);
        Hooks.Patch(AccessTools.PropertyGetter(typeof(GameBuild),"Version"),prefix:Hook(nameof(TestVersion)));
        var environment=ModSyncInventory.Saves;
        environment.Publish(environment.Begin(),[new SyncMod { Id="LanCrew",Loaded=true,Fingerprint="core",Version=LanCrew.Plugin.Version }]);
        foreach(var name in new[]{"Active","Settings","Catalog"})
            Hooks.Patch(AccessTools.PropertyGetter(PluginType,name),prefix:Hook("Test"+name));
        Hooks.Patch(PluginType.GetNestedTypes(BindingFlags.NonPublic).Append(PluginType).SelectMany(t=>AccessTools.GetDeclaredMethods(t)).Single(m=>m.Name.StartsWith("<Decide>g__Valid|")),prefix:Hook(nameof(Valid)));
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(PluginType,"Decide")),transpiler:Hook(nameof(GameBoundaries)));
        Hooks.Patch(AccessTools.Method(PluginType,"ValidateSnapshot"),prefix:Hook(nameof(TrackValidation)));
        Hooks.Patch(AccessTools.Method(typeof(RunCatalog),"Commit"),prefix:Hook(nameof(BeforeWrite)),postfix:Hook(nameof(AfterWrite)));
    }
    static void TryRestart(RunCatalog c,RunEntry e,Fault inject,string kind){
        ActiveEntry=e;Catalog=c;confirms=exits=hosts=writes=0;notice=null;validations.Clear();
        fault=inject;
        try {
            var mode=Enum.Parse(AccessTools.Inner(PluginType,"Restart"),kind);
            Invoke<Task>("Decide",true,mode,null).GetAwaiter().GetResult();
        }finally{fault=Fault.None;}
        Check(confirms==1&&hosts==0&&notice!=null,$"unexpected flow {confirms}/{hosts}/{notice}");
        if(inject==Fault.None)Check(exits==1&&notice=="TEST_EXIT","did not reach exit: "+notice);
        else {
            Check(exits==0&&writes==1,"restart not blocked before exit");
            if(inject==Fault.CorruptNew)Check(notice!.Contains("角色不匹配"),"unexpected failure: "+notice);
            else Check(notice!.Contains("revisions"),"unexpected write failure: "+notice);
        }
        Check(c.Read(e.Id).Revision==e.Revision&&c.ReadPayload(e).SequenceEqual(Payload(e.Floor)),"original changed");
    }
}
