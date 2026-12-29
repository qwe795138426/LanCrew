using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using LanCrew;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

static partial class MenuTests
{
    static readonly BindingFlags Flags=BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance|BindingFlags.Static;
    static int passed;
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
    static void Pass(string message){passed++;Console.WriteLine("PASS "+message);}
    static T Field<T>(object instance,string name)=>(T)instance.GetType().GetField(name,Flags)!.GetValue(instance)!;
    static object? Invoke(object instance,string method,params object[] args)=>instance.GetType().GetMethod(method,Flags)!.Invoke(instance,args);
    static Button Find(Node parent,string title)=>NativeUi.Walk(parent).OfType<Button>().Single(b=>b.Text==title);
    static object Owner(NativePage page)=>page.CloseRequested!.Target!;
    static LineEdit Edit(NativePage page,string name)=>Field<LineEdit>(Owner(page),name);
    static NMultiplayerSubmenu NewMenu()
    {
        var menu=new NMultiplayerSubmenu{Name="Multiplayer",Size=new(1920,1080)};
        var original=new VBoxContainer{Name="ButtonContainer"};original.AddChild(new Button{Text="Native"});menu.AddChild(original);
        World.Tree.Root.AddChild(menu);return menu;
    }
    static NativePage Open(NMultiplayerSubmenu menu,LanPage page)
    {
        var entry=page switch {LanPage.Create=>"CreateLan",LanPage.Join=>"JoinLan",_=>"Settings"};
        menu.GetNode<Button>("LanCards/CardLayout/"+entry).EmitPressed();
        return menu.GetNode<NativePage>("LanCoopPanel");
    }
    static void Cancel(NativePage page)
    {
        Check(NativeUi.Top==page,"wrong top on cancel");
        Check(NativeUi.HandleInput(new InputEvent{Cancel=true}),"cancel not handled");Node.Flush();
    }
    static void Reset()
    {
        LanSession.Settings=new(){PlayerId=8001,PlayerName="菜单测试",HostPort=41234,ExternalEndpoint="invite.invalid:42234",QuickReloadHotkey="Ctrl+F8",ShareMods=true,
            RecentConnections=["friend.invalid:43334"],RecentFriends=new(){["friend.invalid:43334"]=new("朋友",DateTimeOffset.Parse("2025-01-02T00:00:00Z"))}};
        LanSession.HostHandler=null;LanSession.JoinHandler=null;LanSession.JoinedRoom=null;LanSession.HostBlock=null;LanSession.JoinBlock=null;
        ModSyncWorkflow.Handler=null;ModSyncWorkflow.ProfileRoom=null;ModSyncWorkflow.PendingAddress=null;ModSyncWorkflow.PendingStatus=null;AdmissionTransport.Handler=null;SavedRolePicker.Handler=null;
        ModSyncInventory.ReadyHandler=null;ModSyncTransport.ReadHandler=null;ModSyncTransport.WireReply=null;AdmissionTransport.WireReply=null;GD.WarningSink=null;
        new SettingsStore("settings.json").Save(LanSession.Settings);
        LanSession.Saves=LanSession.Hosts=LanSession.Joins=LanSession.HostChecks=LanSession.JoinChecks=0;
        AdmissionTransport.Requests=ModSyncWorkflow.Checks=ModSyncWorkflow.PendingCalls=WorkshopOrganizationWorkflow.LastCalls=0;
    }
    static void Measure(string version,string platform)
    {
        Reset();LanCapability.Platform=platform;var menu=NewMenu();Metrics.Reset();
        var start=Stopwatch.GetTimestamp();MultiplayerUi.Attach(menu);Dump("menu",Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        foreach(var kind in Enum.GetValues<LanPage>())
        {
            Metrics.Reset();start=Stopwatch.GetTimestamp();var page=Open(menu,kind);
            Dump(kind.ToString(),Stopwatch.GetElapsedTime(start).TotalMilliseconds,page);Cancel(page);
        }
        menu.Free();Node.Flush();
        void Dump(string name,double ms,Node? root=null)
        {
            var nodes=NativeUi.Walk(root??menu).ToArray();
            Console.WriteLine($"MEASURE version={version} platform={platform} page={name} nodes_new={Metrics.Nodes} controls={nodes.OfType<Control>().Count()} buttons={nodes.OfType<Button>().Count()} inputs={nodes.OfType<LineEdit>().Count()} hidden={nodes.OfType<Control>().Count(c=>!c.IsVisibleInTree())} styles_new={Metrics.Styles} themes_new={Metrics.Themes} theme_changes={Metrics.ThemeChanges} live_theme_changes={Metrics.LiveThemeChanges} focus_writes={Metrics.FocusWrites} focus_grabs={Metrics.FocusGrabs} managed_ms={ms:F3}");
        }
    }
    static async Task Main(string[] args)
    {
        if(args.Contains("--lifetime")){LifetimeRegressions();await Resources();return;}
        if(args.Contains("--hud-work")){Console.WriteLine("BOUNDARY source-linked LobbyWarmup + managed Godot model, NOT native worker pool or real engine signals.");await Resources();ResourceFailures();return;}
        if(args.Contains("--hud-work-failure")){await RoleFailure();return;}
        if(args.Contains("--hud-pump-probe")){
            Console.WriteLine("BOUNDARY source-linked warmup pump order; managed signals only.");
            LobbyWarmup.Roles(World.Tree);int before=World.Tree.FrameHandlers;LobbyWarmup.Start(World.Tree);int after=World.Tree.FrameHandlers;
            for(int i=0;i<40&&World.Tree.FrameHandlers>0;i++)World.Tree.Tick();
            Console.WriteLine($"OBSERVE Roles-before-Start handlersBefore={before} handlersAfter={after} remaining={World.Tree.FrameHandlers}");
            Check(before==1&&after==1&&World.Tree.FrameHandlers==0,"duplicate ProcessFrame pump");return;
        }
#if !HISTORICAL_MENU
        if(args.Contains("--join")){await ReturnUiTests();return;}
#endif
        var baseline=args.Contains("--baseline");
        Console.WriteLine("BOUNDARY source-linked production UI; managed Godot model + inert game/network boundaries; synthetic settings under isolated cwd. NOT real Godot/game latency; 200ms/50ms unmeasured.");
        foreach(var platform in new[]{"Windows","Linux","Android"})Measure(baseline?"baseline-0.7.1":"current-0.8.18",platform);
        if(baseline)return;
        LanCapability.Platform="Windows";
        Lifecycle();ReenterWithPage();Tabs();await ScopeAndCancellation();await NetworkFailureUiTests();await LateComparison();PlatformScopes();LifetimeRegressions();await Resources();Collectability();
        Console.WriteLine($"PASS menu targeted total={passed}; no real game/install/settings/saves/FRP access");
    }
    static void Lifecycle()
    {
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);
        var holder=menu.GetNode<Control>("LanCards/CardLayout");
        var buttons=NativeUi.Walk(menu).OfType<Button>().Where(b=>b.Text!="Native").ToArray();
        Check(buttons.All(b=>b.ThemeAssignments==1),"button painted more than once");
        Check(ReferenceEquals(holder.GetNode<Button>("CreateLan").Theme,holder.GetNode<Button>("JoinLan").Theme)&&ReferenceEquals(holder.GetNode<Button>("JoinLan").Theme,holder.GetNode<Button>("Settings").Theme),"card themes not shared");
        var originalNodes=NativeUi.Walk(menu).ToArray();var styleCount=Metrics.Styles;
        var captures=ModSyncInventory.Captures;var recovers=RunStorage.Recovers;
        int handlers=SignalCount(menu);
        Metrics.Quiet=true;
        for(int i=0;i<5000;i++)
        {
            MultiplayerUi.Attach(menu);menu.Visible=false;menu.Visible=true;
            World.Tree.Root.RemoveChild(menu);Check(buttons.All(b=>b.PressedHandlers==0),"handlers survived exit");
            World.Tree.Root.AddChild(menu);MultiplayerUi.Attach(menu);
            Check(buttons.All(b=>b.PressedHandlers==1),"missing/duplicate handler after reentry");
            Check(SignalCount(menu)==handlers,"signal growth");
        }
        Metrics.Quiet=false;
        Check(originalNodes.SequenceEqual(NativeUi.Walk(menu))&&Metrics.Styles==styleCount,"reconstructed same menu");
        Check(captures==ModSyncInventory.Captures&&recovers==RunStorage.Recovers,"repeated startup/lease work");
        Check(ReferenceEquals(holder,menu.GetNode<Control>("LanCards/CardLayout")),"holder identity changed");
        var page=Open(menu,LanPage.Create);Check(NativeUi.Top==page,"entry disabled after reentry");Cancel(page);
        var writes=Metrics.FocusWrites;NativeUi.FocusLoop(menu);writes=Metrics.FocusWrites;NativeUi.FocusLoop(menu);
        Check(writes==Metrics.FocusWrites,"unchanged focus neighbours rewritten");
        menu.Free();Check(buttons.All(b=>b.PressedHandlers==0),"retained dead signals");
        Pass($"same menu instance 5000 hide/exit/reenter cycles; controls unchanged; handlers={handlers} constant; single callback/button; no repeated styles, startup or lease scan");
        int live=0,attach=0,detach=0;
        var signal=new TreeSignal(()=>{live++;attach++;},()=>{live--;detach++;});
        for(int i=0;i<20000;i++){signal.Attach();signal.Attach();Check(live==1,"double attach");signal.Detach();signal.Detach();Check(live==0,"double detach");}
        Check(attach==20000&&detach==20000,"unbalanced lifetime");
        Pass("TreeSignal 20000 duplicate attach/detach cycles balanced; stable focus order avoids writes; lobby buttons styled once with shared theme");
        menu=NewMenu();NativeUi.Notice(menu,"保护提示","临时夹具");var notice=NativeUi.Top!;var focused=notice.GetViewport().GuiGetFocusOwner();
        MultiplayerUi.Attach(menu);Check(ReferenceEquals(focused,notice.GetViewport().GuiGetFocusOwner()),"lobby stole modal focus");Cancel(notice);menu.Free();
        Pass("initial lobby attach cannot steal focus from an existing recovery/lease notice");
    }
    static void ReenterWithPage()
    {
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);
        var lobby=NativeUi.Walk(menu).ToArray();var handlers=SignalCount(menu);var settings=File.ReadAllBytes("settings.json");
        Metrics.Quiet=true;
        foreach(var kind in Enum.GetValues<LanPage>())for(var i=0;i<100;i++)
        {
            var old=Open(menu,kind);Edit(old,"_name").Text="未提交";
            World.Tree.Root.RemoveChild(menu);
            Check(old.IsQueuedForDeletion() && Field<bool>(Owner(old),"_disposed") && NativeUi.Top==null,"detach retained active "+kind);
            if(i%2==1)Node.Flush(); // Cover immediate reparent AND a frame spent off-tree.
            World.Tree.Root.AddChild(menu);
            Check(!menu.HasNode("LanCoopPanel") && lobby.SequenceEqual(NativeUi.Walk(menu)),"stale child reentered "+kind);
            var fresh=Open(menu,kind);
            Check(!ReferenceEquals(old,fresh) && NativeUi.Top==fresh && Edit(fresh,"_name").Text==LanSession.Settings.PlayerName,"retained draft/controller "+kind);
            Find(fresh,"返回").Click();Node.Flush();
            Check(!GodotObject.IsInstanceValid(old) && !GodotObject.IsInstanceValid(fresh) && NativeUi.Top==null,"back did not retire page "+kind);
            Cancel(Open(menu,kind));Check(SignalCount(menu)==handlers && !menu.HasNode("LanCoopPanel"),"Esc or handlers after reparent "+kind);
        }
        Metrics.Quiet=false;menu.Free();Check(LanSession.Saves==0 && settings.SequenceEqual(File.ReadAllBytes("settings.json")),"detach persisted a draft");
        Pass("300 reentries with open create/join/settings page (half before deletion flush): lobby identity retained, old page gone, fresh button/back/Esc and signals valid, no draft saved");
    }
    static void Tabs()
    {
        foreach(var steamAvailable in new[]{true,false})
        {
            MegaCrit.Sts2.Core.Platform.Steam.SteamInitializer.Initialized=steamAvailable;
            Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);
            var lan=menu.GetNode<Button>("LanMenuTabs/LanTab");var steam=menu.GetNode<Button>("LanMenuTabs/SteamTab");
            void Selected(bool local)=>Check(lan.ButtonPressed==local && steam.ButtonPressed!=local && menu.GetNode<Control>("LanCards").Visible==local &&
                menu.GetNode<Control>("ButtonContainer").Visible!=local,"tabs not exclusive or mismatch visible page");
            void Repeat(Button button,bool local){
                var saves=LanSession.Saves;var grabs=Metrics.FocusGrabs;var writes=Metrics.FocusWrites;
                for(var i=0;i<100;i++){button.Click();Selected(local);}
                Check(saves==LanSession.Saves && grabs==Metrics.FocusGrabs && writes==Metrics.FocusWrites,"rejected/repeated tab changed preference or focus");
            }
            Selected(true);Repeat(lan,true);
            if(steamAvailable){
                steam.Click();Selected(false);Repeat(steam,false);
                LanSession.Active=true;Repeat(lan,false);LanSession.Active=false;
                lan.Click();Selected(true);Check(LanSession.Saves==2,"preference did not follow real switches");
                // A late Pressed from behind a modal must not change either the UI or preference.
                var modal=Open(menu,LanPage.Settings);Repeat(lan,true);Repeat(steam,true);Cancel(modal);
            }else{Check(steam.Disabled,"offline tab not disabled");Repeat(steam,true);}
            menu.Free();
        }
        MegaCrit.Sts2.Core.Platform.Steam.SteamInitializer.Initialized=true;
        Pass("toggle-before-Pressed: exactly one visible tab selected after re-presses, real switches, modal/session veto and Steam offline; unchanged selection never saves or refocuses");
    }
    static int SignalCount(Node node)=>new[]{node}.Concat(NativeUi.Walk(node)).Sum(n=>n is Control c?c.ControlSignals+(c is BaseButton b?b.PressedHandlers:0):n.NodeSignals);
    static async Task ScopeAndCancellation()
    {
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);var settings=LanSession.Settings;
        foreach(var kind in Enum.GetValues<LanPage>())
        {
            var raw=File.ReadAllBytes("settings.json");int saves=LanSession.Saves,host=LanSession.HostChecks,join=LanSession.JoinChecks;
            var page=Open(menu,kind);var owner=Owner(page);
            Check((Field<LineEdit?>(owner,"_address")!=null)==(kind==LanPage.Join),"hidden join input built");
            Check((Field<LineEdit?>(owner,"_runName")!=null)==(kind==LanPage.Create),"hidden create input built");
            Check((Field<LineEdit?>(owner,"_reloadKey")!=null)==(kind==LanPage.Settings),"hidden settings input built");
            Check(LanSession.HostChecks-host==(kind==LanPage.Create?1:0)&&LanSession.JoinChecks-join==(kind==LanPage.Join?1:0),"unrelated gate checks");
            var nodes=Metrics.Nodes;LanPanel.Open(menu,kind);Check(Metrics.Nodes==nodes,"duplicate/modal page constructed");
            if(kind!=LanPage.Join)Check(ReferenceEquals(Edit(page,"_name").Theme,Edit(page,"_port").Theme)&&ReferenceEquals(Edit(page,"_port").Theme,Edit(page,"_external").Theme),"input themes not shared");
            Edit(page,"_name").Text="取消编辑";Cancel(page);
            Check(settings.PlayerName=="菜单测试"&&LanSession.Saves==saves&&raw.SequenceEqual(File.ReadAllBytes("settings.json")),"cancel wrote settings");
        }
        Check(ModSyncWorkflow.PendingCalls==1&&WorkshopOrganizationWorkflow.LastCalls==1,"unrelated pending work");
        Pass("three real button entries: only own controls/gates; duplicate open rejected; Escape cancels without persisting any edits");

        var create=Open(menu,LanPage.Create);Edit(create,"_name").Text="房主";Edit(create,"_port").Text="45555";Edit(create,"_external").Text="new.invalid:46666";
        Field<CheckButton>(Owner(create),"_shareMods").ButtonPressed=false;
        settings.QuickReloadHotkey="Ctrl+F10";
        Find(create,"创建房间").EmitPressed();Node.Flush();
        Check(LanSession.Hosts==1&&settings.PlayerId==8001&&settings.HostPort==45555&&settings.QuickReloadHotkey=="Ctrl+F10"&&!settings.ShareMods,"create overwrote unrelated settings");
        var joinPage=Open(menu,LanPage.Join);var joinOwner=Owner(joinPage);
        settings.HostPort=47777;settings.ExternalEndpoint="changed.invalid:48888";settings.QuickReloadHotkey="Alt+F9";
        Edit(joinPage,"_name").Text="加入者";
        Find(joinPage,"连接房间").EmitPressed();Node.Flush();
        Check(LanSession.Joins==1&&settings.PlayerName=="加入者"&&settings.PlayerId==8001&&settings.HostPort==47777&&settings.ExternalEndpoint=="changed.invalid:48888"&&settings.QuickReloadHotkey=="Alt+F9"&&!settings.ShareMods,"join overwrote hidden fields");
        var preferences=Open(menu,LanPage.Settings);
        Edit(preferences,"_reloadKey").Text="Ctrl+F7";Edit(preferences,"_port").Text="49999";
        Edit(preferences,"_sameKey").Text="ctrl+f7";Edit(preferences,"_randomKey").Text="Shift+F10";
        var previousSaves=LanSession.Saves;Find(preferences,"保存设置").EmitPressed();
        Check(LanSession.Saves==previousSaves&&settings.QuickReloadHotkey=="Alt+F9"&&settings.HostPort==47777,"conflicting bindings partially saved fields");
        Edit(preferences,"_sameKey").Text="Shift+F9";
        var numbers=NativeUi.Walk(preferences).OfType<SpinBox>().ToArray();Check(numbers.Length==2,"backup/opacity options absent");numbers[0].Value=7;numbers[1].Value=75;
        NativeUi.Walk(preferences).OfType<OptionButton>().Single().Select(2);
        foreach(var button in NativeUi.Walk(preferences).OfType<CheckButton>())button.ButtonPressed=true;
        Find(preferences,"保存设置").EmitPressed();
        Check(settings.SameRestartHotkey=="Shift+F9"&&settings.RandomRestartHotkey=="Shift+F10"&&settings.QuickReloadHotkey=="Ctrl+F7"&&settings.HostPort==49999&&settings.PlayerId==8001&&!settings.ShareMods,"settings scope");
        var options=File.ReadAllText("sts2_lan_coop/crew.json");
        Check(options.Contains("\"Backups\":7")&&options.Contains("\"Corner\":2")&&options.Contains("\"Opacity\":75")&&options.Contains("\"ConfirmEvery\":true")&&options.Contains("\"AllowPeerReload\":true"),"original options lost");Cancel(preferences);
        Pass("create/join/settings save only relevant fields; concurrent port/invite/hotkey changes preserved; identity/history/share flag and all five existing Crew options retained");

        joinPage=Open(menu,LanPage.Join);joinOwner=Owner(joinPage);Edit(joinPage,"_name").Text="";
        int savesBefore=LanSession.Saves;
        AdmissionTransport.Handler=_=>Task.FromResult(new AdmissionMessage{Session="preview",Name="test",NativeMessages=["A"]});
        await (Task)Invoke(joinOwner,"Inspect")!;
        Check(LanSession.Saves==savesBefore&&Field<AdmissionMessage?>(joinOwner,"_inspected")?.Session=="preview","inspect saved nickname/settings");
        Edit(joinPage,"_name").Text="正常";ModSyncWorkflow.ProfileRoom="replacement";AdmissionTransport.Handler=_=>Task.FromResult(new AdmissionMessage{Session="replacement",NativeMessages=["A"]});
        int requests=AdmissionTransport.Requests;await (Task)Invoke(joinOwner,"Join")!;Node.Flush();
        Check(AdmissionTransport.Requests==requests+1&&LanSession.JoinedRoom?.Session=="replacement","joined stale preview");
        Check(typeof(Plugin).GetField("checkedAddress",Flags)!.GetValue(null)==null,"closed page retained session endpoint");
        Pass("inspect does not persist fields; join always requests fresh admission after mod check; close clears cached preview/session/address");

        joinPage=Open(menu,LanPage.Join);joinOwner=Owner(joinPage);
        ModSyncWorkflow.PendingAddress!("pending.invalid:41111");Check(Edit(joinPage,"_address").Text=="pending.invalid:41111","pending initial fill lost");
        Edit(joinPage,"_address").Text="edited.invalid:42222";ModSyncWorkflow.PendingAddress!("late.invalid:43333");ModSyncWorkflow.PendingStatus!("old pending status");
        Check(Edit(joinPage,"_address").Text=="edited.invalid:42222"&&joinPage.Status.Text=="","pending overwrote user edit/status");
        var lateAddress=ModSyncWorkflow.PendingAddress;Cancel(joinPage);lateAddress!("late.invalid:43333");
        Check(Edit(joinPage,"_address").Text=="edited.invalid:42222","late pending touched closed page");
        Pass("pending result fills only untouched current join page; no cross-page or late overwrite");

        joinPage=Open(menu,LanPage.Join);joinOwner=Owner(joinPage);
        var pending=new TaskCompletionSource<AdmissionMessage>();CancellationToken captured=default;int cancellations=0;
        AdmissionTransport.Handler=token=>{captured=token;token.Register(()=>cancellations++);return pending.Task;};
        var inspecting=(Task)Invoke(joinOwner,"Inspect")!;Cancel(joinPage);Cancel(joinPage);
        Check(captured.IsCancellationRequested&&cancellations==1,"Escape missed/doubled request cancel");
        pending.SetResult(new(){Session="late",Name="late"});await inspecting;
        Check(Field<AdmissionMessage?>(joinOwner,"_inspected")==null&&Field<VBoxContainer>(joinOwner,"_slots").GetChildren().Length==0,"cancelled inspect accepted late result");
        Check(!Field<bool>(joinOwner,"_busy"),"cancelled page stuck busy");Cancel(joinPage);
        Pass("cancelled inspect rejects success from token-ignoring late provider and restores busy/focus state");

        joinPage=Open(menu,LanPage.Join);joinOwner=Owner(joinPage);var checking=new TaskCompletionSource<bool>();
        ModSyncWorkflow.Handler=token=>{captured=token;return checking.Task;};requests=AdmissionTransport.Requests;
        var joining=(Task)Invoke(joinOwner,"Join")!;Cancel(joinPage);checking.SetResult(true);await joining;
        Check(captured.IsCancellationRequested&&requests==AdmissionTransport.Requests,"cancelled precheck proceeded to admission");Cancel(joinPage);ModSyncWorkflow.Handler=null;
        joinPage=Open(menu,LanPage.Join);joinOwner=Owner(joinPage);
        ModSyncWorkflow.ProfileRoom="role-room";AdmissionTransport.Handler=_=>Task.FromResult(new AdmissionMessage{Session="role-room",Resume=true,EnvironmentHash=ModSyncInventory.LastEnvironment});var choosing=new TaskCompletionSource<SavedRolePicker.Choice?>();
        SavedRolePicker.Handler=token=>{captured=token;return choosing.Task;};int joins=LanSession.Joins;
        joining=(Task)Invoke(joinOwner,"Join")!;Cancel(joinPage);choosing.SetResult(new(new(){Session="role-room"},8001));await joining;
        Check(captured.IsCancellationRequested&&LanSession.Joins==joins,"cancelled role choice proceeded to join");Cancel(joinPage);SavedRolePicker.Handler=null;
        Pass("cancel at mod-check and saved-role awaits prevents all later admission/native-join side effects");
        joinPage=Open(menu,LanPage.Join);joinOwner=Owner(joinPage);AdmissionTransport.Handler=null;ModSyncWorkflow.ProfileRoom=null;
        LanSession.JoinHandler=token=>{captured=token;return Task.Delay(Timeout.Infinite,token);};
        joining=(Task)Invoke(joinOwner,"Join")!;Cancel(joinPage);await joining;
        Check(captured.IsCancellationRequested&&!Field<bool>(joinOwner,"_busy"),"native join cancellation not restored");Cancel(joinPage);LanSession.JoinHandler=null;
        Pass("native join cancellation token forwarded; repeated Escape cancels request once; no disposed-token reuse");

        joinPage=Open(menu,LanPage.Join);joinOwner=Owner(joinPage);pending=new();AdmissionTransport.Handler=token=>{captured=token;return pending.Task;};
        inspecting=(Task)Invoke(joinOwner,"Inspect")!;joinPage.QueueFree();Node.Flush();Check(captured.IsCancellationRequested,"tree exit missed cancellation");
        var replacement=Open(menu,LanPage.Create);var status=replacement.Status.Text;
        pending.SetResult(new(){Session="old-session"});await inspecting;
        Check(replacement.Status.Text==status&&Field<AdmissionMessage?>(joinOwner,"_inspected")==null,"old async result polluted new page");Cancel(replacement);
        Pass("tree exit during request cancels once; late old-room result cannot populate next create page");

        LanSession.HostHandler=async (parent,_)=>{if(!await NativeUi.Confirm(parent,"建房确认","临时夹具", "确认"))throw new OperationCanceledException("已取消");};
        create=Open(menu,LanPage.Create);Find(create,"创建房间").EmitPressed();var modal=NativeUi.Top!;
        Check(modal!=create,"host confirmation boundary missing");Cancel(modal);
        await Task.Yield();Check(!Field<bool>(Owner(create),"_busy"),"cancelled host confirmation stuck");Cancel(create);
        var lobbySignals=SignalCount(menu);
        create=Open(menu,LanPage.Create);Find(create,"创建房间").Click();modal=NativeUi.Top!;
        World.Tree.Root.RemoveChild(menu);World.Tree.Root.AddChild(menu);
        Check(modal!=create && modal.IsQueuedForDeletion() && NativeUi.Top==null,"root-mounted confirmation outlived menu");
        Cancel(Open(menu,LanPage.Join));Check(SignalCount(menu)==lobbySignals,"retained modal owner subscription");LanSession.HostHandler=null;
        Pass("host confirmation Escape restores create; menu exit cancels its root-mounted prompt, immediate join reentry succeeds with no retained modal signal");

        var scan=new TaskCompletionSource();int afterScan=0;captured=default;
        LanSession.HostHandler=async (_,token)=>{captured=token;await scan.Task;token.ThrowIfCancellationRequested();afterScan++;};
        create=Open(menu,LanPage.Create);Find(create,"创建房间").Click();
        Check(NativeUi.Top==create && captured.CanBeCanceled && !captured.IsCancellationRequested && create.Busy,"missing cancellable pre-dialog host wait");
        Find(create,"取消操作").Click();Check(captured.IsCancellationRequested && !scan.Task.IsCompleted,"cancel did not reach host wait");
        scan.SetResult();Check(SpinWait.SpinUntil(()=>!create.Busy,2000) && afterScan==0 && NativeUi.Top==create,"cancelled precheck continued or closed create");
        Find(create,"返回").Click();Node.Flush();LanSession.HostHandler=null;
        Pass("real create/cancel-operation buttons while precheck suspended and no modal: token cancelled before scan released, no continuation to host, return restored");
        menu.Free();Node.Flush();
    }
    static async Task LateComparison()
    {
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);
        AdmissionTransport.Handler=_=>Task.FromResult(new AdmissionMessage{Session="preview",NativeMessages=["A"]});
        var profile=new SyncProfile{Session="preview",Game=GameBuild.Version,Mods=ModSyncInventory.Saves.Preview(out _)};
        object? Cached(string name)=>typeof(Plugin).GetField(name,Flags)!.GetValue(null);
        bool Empty()=>Cached("checkedAddress")==null && Cached("checkedPanel")==null && Cached("checkedScan")==null &&
            Equals(Cached("checkedSession"),"") && Equals(Cached("comparison"),"") && Equals(Cached("checkedAt"),0L);
        foreach(var phase in new[]{"profile","inventory","error"})
        {
            var read=new TaskCompletionSource<SyncProfile>();var inventory=new TaskCompletionSource();
            ModSyncTransport.ReadHandler=()=>phase=="inventory"?Task.FromResult(profile):read.Task;
            ModSyncInventory.ReadyHandler=()=>phase=="inventory"?inventory.Task:Task.CompletedTask;
            var page=Open(menu,LanPage.Join);var panel=Owner(page);
            await (Task)Invoke(panel,"Inspect")!;
            var label=NativeUi.Walk(page).OfType<Label>().Single(l=>l.Text.Contains("正在对照"));var before=label.Text;
            Check(label.NodeSignals==1 && !page.Busy,"comparison was not awaiting its boundary");
            if(phase=="inventory")page.QueueFree();else Find(page,"返回").Click();
            Check(page.IsQueuedForDeletion() && label.IsInsideTree() && Field<bool>(panel,"_disposed")== (phase!="inventory"),"test missed pre-flush window");
            if(phase=="inventory")inventory.SetResult();else if(phase=="error")read.SetException(new IOException("late fixture failure"));else read.SetResult(profile);
            Check(SpinWait.SpinUntil(()=>label.NodeSignals==0,2000) && label.Text==before && Empty(),"late comparison wrote label/session/address after "+phase);
            Node.Flush();
        }
        ModSyncTransport.ReadHandler=null;ModSyncInventory.ReadyHandler=null;
        var live=Open(menu,LanPage.Join);await (Task)Invoke(Owner(live),"Inspect")!;
        Check(Cached("checkedAddress") is Endpoint && Equals(Cached("checkedSession"),"preview"),"live comparison failed to publish");
        Cancel(live);Check(Empty(),"live comparison retained after close");menu.Free();
        Pass("late profile success/error after Dispose and late inventory success while QueueFree pending: label still in tree, callback finished before flush, no label/cache writes; live comparison publishes and clears");
    }
    static void PlatformScopes()
    {
        foreach(var platform in new[]{"Windows","Linux","Android"})
        {
            Reset();LanCapability.Platform=platform;var menu=NewMenu();MultiplayerUi.Attach(menu);var page=Open(menu,LanPage.Create);
            Edit(page,"_name").Text="新昵称";Edit(page,"_port").Text="0";Find(page,"创建房间").EmitPressed();
            Check(LanSession.Hosts==0&&LanSession.Saves==0&&LanSession.Settings.PlayerName=="菜单测试","invalid create partially wrote settings");
            Edit(page,"_port").Text="51234";Find(page,"创建房间").EmitPressed();Node.Flush();
            Check(LanSession.Hosts==1&&LanSession.Settings.ShareMods,"platform-disabled share setting overwritten");
            page=Open(menu,LanPage.Settings);Check((Field<UiAction?>(Owner(page),"_restore")!=null)==LanCapability.Windows,"hidden Windows tools constructed");
            Edit(page,"_name").Text="不能提交";Edit(page,"_reloadKey").Text="invalid shortcut";var before=File.ReadAllBytes("settings.json");Find(page,"保存设置").EmitPressed();
            Check(LanSession.Settings.PlayerName=="新昵称"&&before.SequenceEqual(File.ReadAllBytes("settings.json")),"invalid settings partially committed");Cancel(page);menu.Free();
        }
        LanCapability.Platform="Windows";
        Pass("Windows/Linux/Android branches retain share flag and visible options; no hidden Windows tools; invalid port/hotkey rejects before mutation");
    }
    static async Task Resources()
    {
        Metrics.ForbidSyncResources=true;
        using(var canceled=new CancellationTokenSource()){
            canceled.Cancel();
            try{await LobbyWarmup.Card(World.Tree,canceled.Token);throw new Exception("cancel accepted");}catch(OperationCanceledException){}
            Check(World.Tree.FrameHandlers==0&&Metrics.ThreadedLoads==0,"canceled card scheduled work");
        }
        var task=LobbyWarmup.Card(World.Tree,CancellationToken.None);
        Check(World.Tree.FrameHandlers==1,"role pump missing");
        LobbyWarmup.Start(World.Tree);LobbyWarmup.Start(World.Tree);LobbyWarmup.Roles(World.Tree);
        Check(World.Tree.FrameHandlers==1,"Roles-before-Start duplicate ProcessFrame handler");
        var waitStops=Enumerable.Range(0,32).Select(_=>new CancellationTokenSource()).ToArray();
        var waiters=waitStops.Select(stop=>LobbyWarmup.Card(World.Tree,stop.Token)).ToArray();
        ResourceLoader.StatusOverride=ResourceLoader.ThreadLoadStatus.InProgress;
        for(int i=0;i<6;i++){FrameWork.Publish("fixture-warm-room",true,System.Environment.TickCount64);World.Tree.Tick();}
        Check(Metrics.ThreadedLoads==2 && Metrics.ThreadedGets==0 && !task.IsCompleted && World.Tree.FrameHandlers==1,"in-progress warmup boundary missing");
        foreach(var waiterStop in waitStops)waiterStop.Cancel();
        World.Tree.Tick();
        Check(waiters.All(t=>t.IsCanceled) && World.Tree.FrameWaiters==1,"cancelled warmup waiters retained after next frame");
        foreach(var waiterStop in waitStops)waiterStop.Dispose();
        ResourceLoader.StatusOverride=null;
        for(int i=0;i<40&&!task.IsCompleted;i++){FrameWork.Publish("fixture-warm-room",true,System.Environment.TickCount64);World.Tree.Tick();}
        FrameWork.Publish(null,false,0);
        Check(task.IsCompletedSuccessfully,"threaded role load did not finish");await task;
        for(int i=0;i<40&&World.Tree.FrameHandlers>0;i++)World.Tree.Tick();
        Check(Metrics.SyncLoads==0&&Metrics.ThreadedLoads==2&&Metrics.ThreadedGets==2&&World.Tree.FrameHandlers==0&&World.Tree.FrameWaiters==0,"sync/repeated get or retained frame pump");
        Check(((System.Collections.IDictionary)typeof(Plugin).GetField("waitingIcons",Flags)!.GetValue(null)!).Count==0,"pending icon callback queue retained");
        int loads=Metrics.ThreadedLoads;await LobbyWarmup.Card(World.Tree,CancellationToken.None);Check(Metrics.ThreadedLoads==loads,"cached role asset reloaded");
        using var stop=new CancellationTokenSource();stop.Cancel();try{await LobbyWarmup.Card(World.Tree,stop.Token);throw new Exception("cancel accepted");}catch(OperationCanceledException){}
        Pass("Roles-before-Start: exactly one pump; 2 requests/2 completed gets, zero synchronous loads; cancel-before-request; subscriptions and weak icon callbacks drain; 32 in-progress waiters cancel at next frame under synthetic pressure, shared essential loads still complete");
    }
    static void ResourceFailures()
    {
        var queue=typeof(LobbyWarmup).GetMethod("QueueAsset",Flags)!.MakeGenericMethod(typeof(PackedScene));
        var pump=typeof(LobbyWarmup).GetMethod("Pump",Flags)!;
        void Run(string path,Action<PackedScene?,Exception?> callback){
            queue.Invoke(null,[path,callback]);pump.Invoke(null,[World.Tree,"synthetic fault"]);
            for(int i=0;i<12&&World.Tree.FrameHandlers>0;i++)World.Tree.Tick();
            Check(World.Tree.FrameHandlers==0,"fault retained pump");
        }
        int calls=0;Exception? captured=null;
        ResourceLoader.RequestResult=Error.Failed;
        Run("synthetic-request.tscn",(asset,error)=>{calls++;captured=error;Check(asset==null,"failed asset published");});
        Check(calls==1 && captured is InvalidOperationException,"request error hidden or duplicate completion");
        ResourceLoader.RequestResult=Error.Ok;ResourceLoader.StatusOverride=ResourceLoader.ThreadLoadStatus.Failed;calls=0;captured=null;
        Run("synthetic-status.tscn",(asset,error)=>{calls++;captured=error;});
        Check(calls==1 && captured is InvalidOperationException,"status error hidden");
        ResourceLoader.StatusOverride=null;calls=0;int before=Metrics.ThreadedGets;
        Run("synthetic-callback.tscn",(asset,error)=>{calls++;throw new IOException("synthetic completion fault");});
        Check(calls==1&&Metrics.ThreadedGets==before+1,"completion was caught and invoked again");
        Pass("failed request/status complete once with retained exception; throwing callback not re-entered; all fault pumps detach");
    }
    static async Task RoleFailure()
    {
        Console.WriteLine("BOUNDARY source-linked role failure in managed model; no native WorkerThreadPool executed.");
        ResourceLoader.RequestResult=Error.Failed;
        var task=LobbyWarmup.Card(World.Tree,CancellationToken.None);
        for(int i=0;i<10&&!task.IsCompleted;i++)World.Tree.Tick();
        try{await task;throw new Exception("role failure accepted");}
        catch(InvalidOperationException ex){Check(ex.InnerException is InvalidOperationException,"underlying role load error swallowed");}
        Check(World.Tree.FrameHandlers==0&&Metrics.ThreadedGets==0,"failed resource consumed or pump retained");
        Pass("Card surfaces role load failure with inner exception; request failures logged once per asset; no get on failed resources");
    }
    static void LifetimeRegressions()
    {
        Console.WriteLine("BOUNDARY lifetime: production Confirm/LanPanel subscriptions and async continuations; deterministic managed exit/deletion order, NOT Godot native signals, native memory or game timing.");
        var weak=PromptOwners();
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        Check(weak.All(w=>!w.IsAlive),"root prompt/owner retained after exit and deletion flush");
        Pass($"120 owner cycles (NativePage, NMainMenu, multiplayer): awaited prompt cancels on owner exit, normal decisions preserved, replacement focus safe, {weak.Length} weak references collected");
        weak=RetiredCallbacks();
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        Check(weak.All(w=>!w.IsAlive),"late request/pending callback retained retired controller/control/token source");
        Pass($"96 suspended requests across page destruction/menu reentry/menu rebuild under synthetic pressure: one cancellation, late success/error/pending callbacks inert, fresh entry/focus/back intact, zero freed writes, {weak.Length} weak references collected after providers release delegates");
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference[] PromptOwners()
    {
        Reset();List<WeakReference> weak=[];Metrics.Quiet=true;
        try
        {
            for(int i=0;i<120;i++)
            {
                var menu=NewMenu();MultiplayerUi.Attach(menu);
                Node owner=(i%3) switch {0=>new NativePage{Name="FixtureOwner",Heading="临时原生页"},1=>new NMainMenu{Name="FixtureMain"},_=>menu};
                if(owner!=menu)menu.AddChild(owner);
                var focus=new UiAction(owner is NativePage native?native.Footer:owner,"Owner action",()=>{}).Node;focus.GrabFocus();
                // The production save browser passes a NativePage; solo continue passes NMainMenu.
                var originalSignals=owner.NodeSignals;
                var accepted=NativeUi.Confirm(owner,"临时确认","不读写存档或连接网络");var normal=NativeUi.Top!;
                Find(normal,i%2==0?"确认":"取消").Click();
                Check(accepted.IsCompletedSuccessfully && accepted.Result==(i%2==0),"live prompt decision changed");
                Node.Flush();Check(owner.NodeSignals==originalSignals && World.Tree.Viewport.Focus==focus,"prompt close retained owner subscription or lost focus");
                var pending=NativeUi.Confirm(owner,"等待所有者退出","临时夹具");var old=NativeUi.Top!;
                var oldButtons=NativeUi.Walk(old).OfType<Button>().ToArray();
                weak.Add(new(owner));weak.Add(new(old));weak.Add(new(menu));weak.Add(new(focus));
                if(i%2==0)owner.GetParent().RemoveChild(owner);else owner.QueueFree();
                if(i%2!=0)Node.Flush();
                Check(pending.IsCompletedSuccessfully && !pending.Result && (old.IsQueuedForDeletion()||!GodotObject.IsInstanceValid(old)),
                    $"root prompt survived {owner.GetType().Name} exit: task={pending.Status}, top={NativeUi.Top?.Name}");
                // Recreate a native page before flushing the old root-mounted prompt.
                var replacement=new NativePage{Name="Replacement",Heading="新页面"};World.Tree.Root.AddChild(replacement);
                var next=new UiAction(replacement.Footer,"Next action",()=>{}).Node;
#if !HISTORICAL_MENU
                NativeUi.FocusPage(replacement,next);
#else
                next.GrabFocus(); // Pre-FocusPage source builds only run --baseline measurements.
#endif
                Node.Flush();
                Check(NativeUi.Top==replacement && World.Tree.Viewport.Focus==next && oldButtons.All(b=>b.PressedHandlers==0),"old prompt exit stole focus/retained callbacks");
                foreach(var b in oldButtons)b.EmitPressed();
                Check(!pending.Result && World.Tree.Viewport.Focus==next,"late old button changed result/focus");
                replacement.Free();if(GodotObject.IsInstanceValid(owner)&&owner!=menu)owner.Free();menu.Free();Node.Flush();
                Check(NativeUi.Top==null,"prompt cycle retained modal");
            }
        }
        finally{Metrics.Quiet=false;}
        return weak.ToArray();
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference[] RetiredCallbacks()
    {
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);List<WeakReference> weak=[];
        Metrics.Quiet=true;Metrics.StrictLifetime=true;Metrics.FreedWrites=0;
        try
        {
            for(int i=0;i<96;i++)
            {
                FrameWork.Publish("fixture-room",true,System.Environment.TickCount64);
                var page=Open(menu,LanPage.Join);var owner=Owner(page);var status=page.Status;
                var buttons=NativeUi.Walk(page).OfType<Button>().ToArray();
                var lateAddress=ModSyncWorkflow.PendingAddress!;var lateStatus=ModSyncWorkflow.PendingStatus!;
                var pending=new TaskCompletionSource<AdmissionMessage>();CancellationToken captured=default;int cancels=0;
                AdmissionTransport.Handler=token=>{captured=token;token.Register(()=>cancels++);return pending.Task;};
                var request=(Task)Invoke(owner,"Inspect")!;var before=status.Text;
                Check(page.Busy && !request.IsCompleted && captured.CanBeCanceled,"request was not suspended");
                weak.Add(new(page));weak.Add(new(owner));weak.Add(new(status));weak.Add(new(Field<CancellationTokenSource>(owner,"_requestCancel")));
                switch(i%3)
                {
                    case 0:page.QueueFree();Node.Flush();break;
                    case 1:World.Tree.Root.RemoveChild(menu);World.Tree.Root.AddChild(menu);Node.Flush();break;
                    default:weak.Add(new(menu));menu.QueueFree();Node.Flush();menu=NewMenu();MultiplayerUi.Attach(menu);break;
                }
                Check(captured.IsCancellationRequested && cancels==1 && !GodotObject.IsInstanceValid(page),"exit did not cancel exactly once/free page");
                var replacement=Open(menu,i%2==0?LanPage.Create:LanPage.Settings);var freshStatus=replacement.Status.Text;
                var focused=World.Tree.Viewport.Focus;var saves=LanSession.Saves;var joins=LanSession.Joins;var hosts=LanSession.Hosts;
                lateAddress("retired.invalid:43333");lateStatus("旧页面回调");
                if(i%2==0)pending.SetResult(new(){Session="old-room",Name="迟到结果"});
                else pending.SetException(new IOException("synthetic retired request failure"));
                Check(request.IsCompleted,"controlled completion failed to settle");request.GetAwaiter().GetResult();
                Check(status.Text==before && replacement.Status.Text==freshStatus && World.Tree.Viewport.Focus==focused &&
                    focused==Edit(replacement,"_name") && Field<CancellationTokenSource?>(owner,"_requestCancel")==null &&
                    Field<AdmissionMessage?>(owner,"_inspected")==null,"retired async callback changed old/new controls or retained request state");
                foreach(var button in buttons){Check(button.PressedHandlers==0,"disposed button kept subscription");button.EmitPressed();}
                Check(LanSession.Saves==saves && LanSession.Joins==joins && LanSession.Hosts==hosts,"stale callbacks persisted/connected/hosted");
                Find(replacement,"返回").Click();Node.Flush();Cancel(Open(menu,LanPage.Join));
                // These stand-ins deliberately own pending delegates until completion; release them like the provider does.
                AdmissionTransport.Handler=null;ModSyncWorkflow.PendingAddress=null;ModSyncWorkflow.PendingStatus=null;
                Check(NativeUi.Top==null && !menu.HasNode("LanCoopPanel") && Metrics.FreedWrites==0,"late write or retained page");
            }
            weak.Add(new(menu));menu.Free();Node.Flush();
        }
        finally{Metrics.Quiet=false;Metrics.StrictLifetime=false;FrameWork.Publish(null,false,0);}
        return weak.ToArray();
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference[] OpenAndDiscard()
    {
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);List<WeakReference> weak=[];
        Metrics.Quiet=true;
        for(int i=0;i<1200;i++)
        {
            var page=Open(menu,(LanPage)(i%3));weak.Add(new(Owner(page)));weak.Add(new(page));Cancel(page);
            Check(NativeUi.Top==null,"page stack retained cancelled page");
        }
        weak.Add(new(menu));weak.Add(new(menu.GetNode<Control>("LanCards/CardLayout")));
        Metrics.Quiet=false;menu.Free();ModSyncWorkflow.PendingAddress=null;ModSyncWorkflow.PendingStatus=null;return weak.ToArray();
    }
    static void Collectability()
    {
        var weak=OpenAndDiscard();GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        Check(weak.All(w=>!w.IsAlive),"disposed page/controller retained by shared resources/events/cache");
        Pass("1200 alternating create/join/settings open/cancel cycles; 2402 weak page/controller/menu/holder references collected; no native/game lifetime claim");
    }
}
