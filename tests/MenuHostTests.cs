using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Godot;
using Label=Godot.Label;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static int menuBorrows, menuFactories;
    static string menuHostStatus="";
    static bool MenuBusy(bool busy,ref bool ____busy){____busy=busy;return false;}
    static string MenuRunName(LineEdit? unused)=>"扫描取消测试";
    static void MenuStatus(Label? unused,string text)=>menuHostStatus=text;
    static void CountMenuBorrow()=>menuBorrows++;
    static bool StopMenuHost(){menuFactories++;throw new OperationCanceledException("测试边界：不创建房主服务");}

    // Keep the compiled Host/CloseOrCancel, token, awaits and catch/finally. Only
    // replace the native text accessors and logger in the engine-less process.
    static IEnumerable<CodeInstruction> MenuHostText(IEnumerable<CodeInstruction> code){
        foreach(var op in code){
            if(op.operand is MethodInfo m){
                if(m.DeclaringType==typeof(LineEdit) && m.Name=="get_Text"){op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(MenuRunName));}
                if(m.DeclaringType==typeof(Label) && m.Name=="set_Text"){op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(MenuStatus));}
                if(m.DeclaringType==typeof(GD) && m.Name=="PushWarning"){op.opcode=OpCodes.Pop;op.operand=null;}
            }
            yield return op;
        }
    }
    static void MenuHostPrecheck(){
        Test("compiled create/cancel handlers at real working-slot scan, with uncancelled control",root=>{
            Scoped(root);AccessTools.Field(typeof(LanSession),"_settings").SetValue(null,Settings);
            HarmonyMethod Hook(string name)=>new(typeof(Tests),name);
            void Prefix(Type type,string method,string replacement)=>Hooks.Patch(AccessTools.Method(type,method),prefix:Hook(replacement));
            Prefix(typeof(LanPanel),"SetBusy",nameof(MenuBusy));Prefix(typeof(LanPanel),"ApplySettings",nameof(NoGameScan));
            var host=AccessTools.Method(typeof(LanPanel),"Host");
            Hooks.Patch(AccessTools.AsyncMoveNext(host),transpiler:Hook(nameof(MenuHostText)));
            Prefix(typeof(LanSession),"GetHostBlockReason",nameof(NoGameScan));Prefix(typeof(LanMobileLifecycle),"ProbeSaveAccess",nameof(NoGameScan));
            Prefix(typeof(RunStorage),"RequireIdle",nameof(NoGameScan));Prefix(typeof(WorkingSlotAccess),"Available",nameof(Valid));
            Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStorage),"Scope"),prefix:Hook(nameof(SoloScope)));
            Hooks.Patch(AccessTools.PropertyGetter(typeof(SaveLibrary),"Catalog"),prefix:Hook(nameof(TestCatalog)));
            Hooks.Patch(AccessTools.PropertyGetter(typeof(SaveLibrary),"WorkingPath"),prefix:Hook(nameof(SoloPath)));
            Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStorage),"Lease"),prefix:Hook(nameof(TempLease)));
            Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RunStorage),"ReleaseLanSlot")),transpiler:Hook(nameof(LeaseBoundaries)));
            Prefix(typeof(NativeUi),"Confirm",nameof(AskSlot));slotAnswer.SetResult(false);
            Prefix(typeof(WorkingSaveLease),"Acquire",nameof(CountMenuBorrow)); // count, do not skip the real temporary lease
            Prefix(typeof(LanSession),"Begin",nameof(NoGameScan));Prefix(typeof(GameBuild),"Host",nameof(StopMenuHost)); // no host or sockets
            var panel=Blank<LanPanel>();AccessTools.Field(typeof(LanPanel),"_menu").SetValue(panel,Blank<NMultiplayerSubmenu>());
            Task Start()=>(Task)host.Invoke(panel,null)!;
            void Wait(Task t)=>t.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            byte[] SteamSlot(int floor)=>Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Payload(floor)).Replace("\"none\"","\"steam\""));
            File.WriteAllBytes(WorkingPath,SteamSlot(5));File.WriteAllBytes(WorkingPath+".backup",SteamSlot(4));var before=Tree(root.RootPath);
            var gate=new TaskCompletionSource<List<SyncMod>>();var scan=ModSyncInventory.Saves.Begin();
            var latest=AccessTools.Field(typeof(ModSyncInventory),"_latest");latest.SetValue(null,gate.Task);
            var pending=AccessTools.Field(typeof(WorkingSlotAccess),"pending");
            var generation=SaveLibrary.ArchiveGeneration;
            var opening=Start();
            Check(!opening.IsCompleted && (bool)pending.GetValue(null)! && slotQuestions==0 && menuBorrows==0,"not suspended at real pre-dialog scan");
            AccessTools.Method(typeof(LanPanel),"CloseOrCancel").Invoke(panel,null);
            Wait(opening); // cancelling this wait must not need (or cancel) the shared scan
            Check(!gate.Task.IsCompleted && !(bool)pending.GetValue(null)! && menuHostStatus=="已取消建房。","cancel did not release wait");
            ModSyncInventory.Saves.Publish(scan,[TestCore]);gate.SetResult([TestCore]);
            Check(menuBorrows==0 && !RunStorage.Lease.Exists && RunStorage.Slot==null && menuFactories==0 && !LanSession.Active &&
                SaveLibrary.ArchiveGeneration==generation && before.SequenceEqual(Tree(root.RootPath)),"cancelled create changed slot/session");
            Console.WriteLine($"OBSERVE cancel-before-scan-release: confirmations={slotQuestions} borrows={menuBorrows} host_factory_calls={menuFactories} lease_exists={RunStorage.Lease.Exists} original_pair_unchanged=true");
            try {
                Wait(Start());
                Check(menuBorrows==1 && RunStorage.Lease.Exists && menuFactories==1 && slotQuestions==0,"uncancelled control did not reach guarded host factory: "+menuHostStatus);
                Console.WriteLine("CONTROL same page/scan without cancel: 1 real temporary lease, 1 guarded factory call; no host service constructed and no network started");
            }finally{Wait(RunStorage.ReleaseLanSlot());latest.SetValue(null,null);}
            Check(!RunStorage.Lease.Exists && before.SequenceEqual(Tree(root.RootPath)),"control did not return fixture files");
        });
    }
}
