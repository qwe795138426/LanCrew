using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static class RoleUiTests
{
    static void Require(bool ok,string issue){if(!ok)throw new Exception(issue);}
    static void Main(){
        var menu=new NMultiplayerSubmenu();World.Tree.Root.AddChild(menu);
        var ep=new Endpoint("roles.invalid",41234);var id=Guid.NewGuid().ToString("N");
        LanSession.Settings=new(){PlayerName="角色测试",PlayerId=9002,RecentConnections=[ep.ToString()]};
        var seat=new JoinedSeat(ep,id,Guid.NewGuid().ToString("N"),2,LanSession.Settings.PlayerId,RunStorage.Scope);
        ClientReturn.Remember(seat);
        var clean=new AdmissionMessage{Session=Guid.NewGuid().ToString("N"),Adventure=id,Resume=true,Revision="verified",EnvironmentHash=ModSyncInventory.LastEnvironment,
            Checkpoint=new string('B',64),Count=3,Slots=[new(){NativeId=1},new(){NativeId=2},new(){NativeId=3}],Occupied=["1"]};
        var current=clean;ModSyncWorkflow.ProfileRoom=clean.Session;var tree=World.Tree;
        void Respond()=>AdmissionTransport.Handler=_=>Task.FromResult(current);
        NativePage Open(bool shortcut){
            Respond();LanPanel.Open(menu,LanPage.Join,shortcut?new(seat,Departure.Rebuild,clean.Session):null);
            if(!shortcut)Action(NativeUi.Top!,"连接房间").Click();
            for(int i=0;i<80 && NativeUi.Top?.Name!="LanSavedRolePicker";i++)tree.Tick();
            return NativeUi.Top is {Name:"LanSavedRolePicker"} picker?picker:throw new Exception("did not reach live role picker");
        }
        static Button Action(Node page,string text)=>NativeUi.Walk(page).OfType<Button>().Single(b=>b.Text==text);
        static NSubmenuButton Card(NativePage p,ulong n)=>NativeUi.Walk(p).OfType<NSubmenuButton>().Single(card=>card.Name=="Slot"+n);
        static void Esc(){Require(NativeUi.HandleInput(new InputEvent{Cancel=true}),"Escape not consumed");Node.Flush();}
        bool Selected(NativePage p,ulong n)=>Card(p,n).GetNode<ReferenceRect>("SelectedBorder").Visible;
        var picker=Open(true);var ok=Action(picker,"确认角色并加入");
        Require(Card(picker,1).Disabled && Selected(picker,2) && !Selected(picker,3) && !ok.Disabled && picker.Status.Text.Contains("预选"),"no legal previous suggestion");
        int calls=AdmissionTransport.Requests;for(int i=0;i<240;i++)tree.Tick();
        Require(AdmissionTransport.Requests==calls && LanSession.Joins==0,"selection reserved or connected without consent");
        current=clean with{Occupied=["1","2"]};ok.Click();
        Require(!Selected(picker,2) && Card(picker,2).Disabled && ok.Disabled && LanSession.Joins==0,"new reservation was overridden");
        Card(picker,3).Click();Require(Selected(picker,3) && !ok.Disabled && LanSession.Joins==0,"substitute was not an explicit choice");
        ok.Click();Node.Flush();Require(LanSession.Joins==1 && LanSession.JoinedSlot==3 && LanSession.JoinedEndpoint==ep,"confirmed substitute did not use ordinary join");
        Console.WriteLine("PASS live return -> ordinary join -> production picker: original suggested, host locked, 240 idle frames zero requests; concurrent reservation clears selection, explicit substitute confirm joins once");

        current=clean;picker=Open(false);ok=Action(picker,"确认角色并加入");current=clean with{Session=Guid.NewGuid().ToString("N")};ok.Click();
        Require(ok.Disabled && !Selected(picker,2) && picker.Status.Text.Contains("已更换") && LanSession.Joins==1,"old role dialog followed a room switch");
        Esc();Esc();current=clean;picker=Open(false);var late=new TaskCompletionSource<AdmissionMessage>();CancellationToken stop=default;
        AdmissionTransport.Handler=token=>{stop=token;return late.Task;};Action(picker,"确认角色并加入").Click();
        Require(picker.Busy,"confirm failed to wait");Esc();Require(stop.IsCancellationRequested && NativeUi.Top?.Name=="LanCoopPanel","busy picker did not cancel");
        late.SetResult(clean);tree.Tick();Require(LanSession.Joins==1 && NativeUi.Top?.Name=="LanCoopPanel","late refresh launched after cancel");Esc();
        ClientReturn.Remember(seat with{Scope="another profile"});current=clean;picker=Open(false);
        Require(!Selected(picker,2) && Action(picker,"确认角色并加入").Disabled,"foreign scope reused old role");Esc();Esc();
        ClientReturn.NewSession();menu.Free();tree.Tick();Console.WriteLine("PASS production picker refresh rejects switched room/profile; Escape during confirmation cancels request; its late success cannot reserve/join. Synthetic Godot card scene and network boundaries.");
    }
}
