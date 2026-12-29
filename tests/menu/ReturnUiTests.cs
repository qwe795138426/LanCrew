using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class MenuTests
{
    static void LatePendingJoin(){
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);
        var friend=new Endpoint("friend.invalid",43334);
        for(int i=0;i<32;i++){
            var page=Open(menu,LanPage.Join);var address=Edit(page,"_address");
            var fill=ModSyncWorkflow.PendingAddress!;var status=ModSyncWorkflow.PendingStatus!;
            var before=LanSession.Joins;
            if(i%2==0){
                // Selecting the default MRU does not change its text. Cancel the first check.
                var ready=new TaskCompletionSource<bool>();ModSyncWorkflow.Handler=_=>ready.Task;
                NativeUi.Walk(page).OfType<Button>().Single(b=>b.Text.Contains("朋友") && b.Text.Contains("检查并加入")).Click();
                Check(page.Busy,"friend did not start precheck");Cancel(page);ready.SetResult(true);ModSyncWorkflow.Handler=null;
                Check(!page.Busy && LanSession.Joins==before,"cancelled precheck joined");
            }else{
                address.Text="edited.invalid:41111";address.Text=friend.ToString();
            }
            var message=page.Status.Text;
            fill("old-plan.invalid:42222");status("old plan verified");
            var preserved=page.Status.Text==message && address.Text==friend.ToString();
            Find(page,"连接房间").Click();Node.Flush();
            Check(LanSession.Joins==before+1 && LanSession.JoinedEndpoint==friend,"late pending plan redirected manual join: "+LanSession.JoinedEndpoint);
            Check(preserved,"pending result replaced the chosen address");
        }
        var fresh=Open(menu,LanPage.Join);ModSyncWorkflow.PendingAddress!("plan.invalid:41111");ModSyncWorkflow.PendingStatus!("verified");
        Check(Edit(fresh,"_address").Text=="plan.invalid:41111" && fresh.Status.Text=="verified" && LanSession.Joins==32,"untouched pending fill or manual gate lost");
        Cancel(fresh);menu.Free();Node.Flush();
        Pass("32 manual joins: cancelled MRU check / edit-back reject late sync-plan address and status; untouched page still fills without connecting");
    }
    static void RetireRootPrompt(){
        var root=World.Tree.Root;
        for(int i=0;i<24;i++){
            var unrelated=NativeUi.Confirm(root,"历史","保留",pageName:"CrewPrompt");
            var key="CrewDecision"+Guid.NewGuid().ToString("N");
            var retired=NativeUi.Confirm(root,"旧房","重建",pageName:key);
            NativeUi.Dismiss(key);
            Check(NativeUi.Top?.Name=="CrewPrompt" && !unrelated.IsCompleted,"old prompt blocked or closed history");
            var fresh=NativeUi.Confirm(root,"新房","重建",pageName:"CrewDecision"+Guid.NewGuid().ToString("N"));
            Node.Flush();
            Check(retired.IsCompletedSuccessfully && !retired.Result && !fresh.IsCompleted,"root dismissal crossed decision lifetime");
            Cancel(NativeUi.Top!);Cancel(NativeUi.Top!);
            Check(!fresh.Result && !unrelated.Result && NativeUi.Top==null,"modal stack retained a root prompt");
        }
        Pass("24 production NativeUi root dismissals: old answer false on tree exit, history and replacement survive");
    }
    static Task ReturnUiTests(){
        LatePendingJoin();RetireRootPrompt();
        Reset();var game=NGame.Instance=new();World.Tree.Root.AddChild(game);
        var main=game.MainMenu=new();game.AddChild(main);var stack=main.SubmenuStack;
        var menu=stack.Multiplayer=NewMenu();MultiplayerUi.Attach(menu);
        var ep=new Endpoint("original.invalid",31337);var seat=new JoinedSeat(ep,Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),2,8001,RunStorage.Scope);
        ClientReturn.Remember(seat);
        var info=new AdmissionMessage{Session=Guid.NewGuid().ToString("N"),Adventure=seat.Adventure,Revision=Guid.NewGuid().ToString("N"),
            Resume=true,EnvironmentHash=ModSyncInventory.LastEnvironment,Count=3,Slots=[new(){NativeId=1},new(){NativeId=2},new(){NativeId=3}],Occupied=["1"],NativeMessages=["A"]};
        var ordinary=new ReturnAddress(seat,Departure.Interrupted,null);
        void Frame()=>World.Tree.Tick();
        void Quiet()=>Check(AdmissionTransport.Requests==0 && ModSyncWorkflow.Checks==0 && LanSession.Joins==0,"automatic/cancelled network traffic");
        void Offer(ReturnAddress? a=null){ClientReturn.Offer(a??ordinary,()=>true);Frame();}
        NativePage Prompt()=>NativeUi.Top is {Name:"CrewReturnOffer"} p?p:throw new Exception("missing return prompt");
        void Click(){Find(Prompt(),"返回原房间").Click();Frame();}
        void Back(){if(NativeUi.Top is {} p)Cancel(p);stack.Pop();Frame();}
        int promptCount=0;
        RunManager.Instance.IsInProgress=true;Offer();Quiet();Check(NativeUi.Top==null,"interrupted native transition");
        RunManager.Instance.IsInProgress=false;NModalContainer.Instance=new(){OpenModal=new Control()};Frame();Quiet();Check(NativeUi.Top==null,"covered native disconnect error");
        NModalContainer.Instance.OpenModal=null;Frame();for(int i=0;i<181;i++)Frame();Quiet();Cancel(Prompt());promptCount++;Quiet();
        Offer();var waiting=Prompt();stack.Push(new Control());Frame();Check(NativeUi.Top==null && waiting.IsQueuedForDeletion(),"unrelated navigation retained offer");stack.Pop();Quiet();
        Offer();var old=Find(Prompt(),"返回原房间");ClientReturn.NewSession();Frame();old.EmitPressed();Quiet();ClientReturn.Remember(seat);ClientReturn.NewSession(keepSeat:true);Check(ClientReturn.LastSeat==seat,"failed join should keep prior successful role hint");
        Offer();RunStorage.Scope="replacement-profile";Click();RunStorage.Scope=seat.Scope;Quiet();
        Offer();LanSession.Settings.PlayerId++;Click();LanSession.Settings.PlayerId--;Quiet();
        Pass("native error/transition respected; waiting 181 UI frames, Escape, menu change, stale prompt, new identity/scope: zero inspection, mod-check or connection");

        var next=Guid.NewGuid().ToString("N");var rebuild=new ReturnAddress(seat,Departure.Rebuild,next);
        AdmissionTransport.Handler=_=>Task.FromResult(info with{Session=next,Adventure=Guid.NewGuid().ToString("N")});
        Offer(rebuild);Click();Check(LanSession.Joins==0 && ModSyncWorkflow.Checks==0 && NativeUi.Top!.Status.Text.Contains("已更换"),"wrong adventure at reused endpoint");
        Find(NativeUi.Top!,"连接房间").Click();Check(LanSession.Joins==0 && ModSyncWorkflow.Checks==0,"retry silently dropped target binding");Back();
        AdmissionTransport.Handler=_=>Task.FromResult(info);Offer(rebuild);Click();Check(LanSession.Joins==0 && ModSyncWorkflow.Checks==0,"wrong destination session");Back();
        info=info with{Session=next};int requests=0;AdmissionTransport.Handler=_=>Task.FromResult(++requests==1?info:info with{Session=Guid.NewGuid().ToString("N")});
        ModSyncWorkflow.ProfileRoom=next;Offer(rebuild);Click();Check(requests==2 && LanSession.Joins==0 && NativeUi.Top!.Status.Text.Contains("房间"),"rebind during mod preflight");Back();
        var read=new TaskCompletionSource<AdmissionMessage>();CancellationToken stop=default;AdmissionTransport.Handler=token=>{stop=token;return read.Task;};
        var checks=ModSyncWorkflow.Checks;Offer(rebuild);Click();var joinPage=NativeUi.Top!;Check(joinPage.Name=="LanCoopPanel" && joinPage.Busy && Edit(joinPage,"_address").Text==ep.ToString() && Edit(joinPage,"_address").Secret,"real join page or original hidden endpoint missing");
        Cancel(joinPage);Check(stop.IsCancellationRequested,"return lookup not cancellable");read.SetResult(info);Check(!joinPage.Busy && ModSyncWorkflow.Checks==checks && LanSession.Joins==0,"late return lookup continued");Back();
        Pass("actual return button opens ordinary join page at original private address (not MRU); wrong session/adventure, rebind, Escape + late lookup never join");

        AdmissionTransport.Handler=_=>Task.FromResult(info);ModSyncWorkflow.ProfileRoom=next;
        AdmissionTransport.Handler=_=>Task.FromResult(info with{EnvironmentHash=new string('C',64)});
        Offer(rebuild);Click();Check(LanSession.Joins==0 && NativeUi.Top!.Status.Text.Contains("模组"),"host profile not pinned to grant");Back();
        AdmissionTransport.Handler=_=>Task.FromResult(info);
        SavedRolePicker.Handler=_=>Task.FromResult<SavedRolePicker.Choice?>(null);
        Offer(rebuild);Click();Check(LanSession.Joins==0 && NativeUi.Top!.Status.Text.Contains("尚未认领"),"role cancel skipped");Back();
        var chosen=0;SavedRolePicker.Handler=_=>{chosen++;return Task.FromResult<SavedRolePicker.Choice?>(new(info,2));};
        stack.Push(menu);Offer(rebuild);Click();Check(chosen==1 && LanSession.Joins==1 && LanSession.JoinedEndpoint==ep && LanSession.JoinedRoom==info,"return from native multiplayer submenu bypassed normal join");Back();
        var stillSame=info with{Resume=false};AdmissionTransport.Handler=_=>Task.FromResult(stillSame);
        var beforeCheck=ModSyncWorkflow.Checks;Offer(new(seat,Departure.Restart,next));Click();Check(LanSession.Joins==1 && ModSyncWorkflow.Checks==beforeCheck,"restart accepted same adventure as a fresh room");Back();
        AdmissionTransport.Handler=_=>Task.FromResult(info with{Running=true});Offer(ordinary);Click();Check(ModSyncWorkflow.Checks==beforeCheck && NativeUi.Top!.Status.Text.Contains("对局中"),"return inspected mods in a running room");Back();
        AdmissionTransport.Handler=_=>Task.FromResult(info);info=info with{Adventure=Guid.NewGuid().ToString("N"),Resume=false};Offer(new(seat,Departure.Restart,next));Click();
        Check(chosen==1 && LanSession.Joins==2 && LanSession.JoinedEndpoint==ep && LanSession.JoinedRoom==info,"restart should use fresh character lobby");Back();
        Offer(ordinary);Click();Check(LanSession.Joins==2,"ordinary loss silently followed unrelated new adventure");Back();
        Pass("returned native submenu + main menu: saved role confirmation/cancel preserved, restart opens new-character path only for announced session; no automatic retry");
        ClientReturn.NewSession();menu.Free();game.Free();NGame.Instance=null;NModalContainer.Instance=null;Frame();
        Console.WriteLine($"PASS return UI: {passed} groups; prompt cancels={promptCount}; successful explicit joins={LanSession.Joins}; synthetic scenes/settings, no sockets");return Task.CompletedTask;
    }
}
