using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Godot;
using LanCrew;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using NetHost = MegaCrit.Sts2.Core.Multiplayer.NetHostGameService;

static class ViewUiTests
{
    const BindingFlags Flags=BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance|BindingFlags.Static;
    static int passed;
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
    static void Pass(string message){passed++;Console.WriteLine("PASS "+message);}
    static T Field<T>(object instance,string name)=>instance.GetType().GetField(name,Flags) is {} f?f.GetValue(instance) is T v?v:throw new Exception("bad field type "+name):throw new Exception("missing field "+name);
    static object? Invoke(object instance,string method,params object[] args)=>instance.GetType().GetMethod(method,Flags)!.Invoke(instance,args);
    static Button Find(Node parent,string title)=>NativeUi.Walk(parent).OfType<Button>().Single(b=>b.Text==title);
    static Button Named(Node parent,string name)=>NativeUi.Walk(parent).OfType<Button>().Single(b=>b.Name==name);
    static object Owner(NativePage page)=>page.CloseRequested!.Target!;
    static LineEdit Edit(NativePage page,string name)=>Field<LineEdit>(Owner(page),name);
    static NMultiplayerSubmenu NewMenu()
    {
        var menu=new NMultiplayerSubmenu{Name="Multiplayer",Size=new(1920,1080)};
        var original=new VBoxContainer{Name="ButtonContainer"};original.AddChild(new Button{Text="Native"});menu.AddChild(original);
        World.Tree.Root.AddChild(menu);return menu;
    }
    static void Reset(string crew="{}")
    {
        Directory.CreateDirectory("sts2_lan_coop");
        LanSession.Settings=new(){PlayerId=8001,PlayerName="界面测试",HostPort=41234,ExternalEndpoint="public.invalid:45555",
            QuickReloadHotkey="Ctrl+F8",SameRestartHotkey="off",RandomRestartHotkey="off",ChatHotkey="F6",ShareMods=true,
            RecentConnections=["friend.invalid:43334","other.invalid:44445"],
            RecentFriends=new(){["friend.invalid:43334"]=new("好朋友",DateTimeOffset.Parse("2025-01-02T03:04:00Z"))}};
        new SettingsStore("settings.json").Save(LanSession.Settings);
        File.WriteAllText(Path.Combine("sts2_lan_coop","crew.json"),crew);
        var parsed=typeof(Plugin).GetMethod("ParseOptions",Flags)!.Invoke(null,[crew]);
        typeof(Plugin).GetField("options",Flags)!.SetValue(null,parsed);
        LanSession.Active=false;LanSession.HostedService=null;LanSession.HostHandler=null;LanSession.JoinHandler=null;
        LanSession.HostBlock=null;LanSession.JoinBlock=null;LanSession.Joins=0;LanSession.Hosts=0;LanSession.Saves=0;LanSession.HostChecks=0;LanSession.JoinChecks=0;
        ModSyncWorkflow.Handler=null;ModSyncWorkflow.ProfileRoom=null;ModSyncWorkflow.PendingAddress=null;ModSyncWorkflow.PendingStatus=null;ModSyncWorkflow.Checks=0;ModSyncWorkflow.PendingCalls=0;
        AdmissionTransport.Handler=null;AdmissionTransport.WireReply=null;AdmissionTransport.Requests=0;
        ModSyncTransport.ReadHandler=null;ModSyncTransport.WireReply=null;ModSyncInventory.ReadyHandler=null;SavedRolePicker.Handler=null;
        GD.WarningSink=null;DisplayServer.Clipboard="sentinel";InvitePanel.AddressSource=null;
    }
    static async Task WaitUntil(Func<bool> condition,string message)
    {
        var watch=Stopwatch.StartNew();
        while(!condition()){if(watch.ElapsedMilliseconds>4000)throw new Exception("timeout: "+message);await Task.Delay(2);}
    }
    static string[] ControlTexts(Node root)=>new[]{root}.Concat(NativeUi.Walk(root)).OfType<Control>()
        .SelectMany(c=>c is Button b?new[]{b.Text,b.TooltipText}:c is Label l?new[]{l.Text}:c is LineEdit e?new[]{e.Text,e.PlaceholderText}:new[]{c.TooltipText}).ToArray();

    static async Task Main()
    {
        Console.WriteLine("BOUNDARY source-linked production compact home, diagnostics, settings, invite and error UI; managed Godot model + inert sockets/game/save boundaries. Synthetic local files only; no real game/install/network.");
        Directory.CreateDirectory("sts2_lan_coop");
        SkinAndGeometry();
        await HomeAndQuickFriends();
        await Diagnostics();
        await SettingsGroupsAndErrors();
        await InviteGeneration();
        await LayoutBoundaries();
        Console.WriteLine($"PASS view targeted total={passed}; no real game/install/settings/saves/FRP access");
    }

    static void SkinAndGeometry()
    {
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);
        var holder=menu.GetNode<Control>("LanCards/CardLayout");
        var recent=holder.GetNode<Label>("QuickFriendsCaption");
        var gap=recent.Position.Y-Named(menu,"History").Position.Y-Named(menu,"History").Size.Y;
        var friend=Named(menu,"QuickFriend0");
        Console.WriteLine($"HOME gap={gap}, friend height={friend.Size.Y}, minimum={friend.CustomMinimumSize.Y}");
        Check(gap>=16 && friend.Size.Y>=friend.CustomMinimumSize.Y,"home sections collide or forced button expansion");
        foreach(var (card,action) in new[]{("CreateLan","Reopen"),("JoinLan","History"),("Settings","Diagnostics")}){
            var top=Named(menu,card);var bottom=Named(menu,action);
            Check(top.Position.X+top.Size.X/2==bottom.Position.X+bottom.Size.X/2,"misaligned home column "+card);
        }
        static StyleBoxFlat Style(Button b,string key)=>(StyleBoxFlat)b.Theme!.Values["Button"+key];
        static double Light(string hex){
            double Channel(int offset){double c=Convert.ToInt32(hex.Substring(offset,2),16)/255d;return c<=.04045?c/12.92:Math.Pow((c+.055)/1.055,2.4);}
            return .2126*Channel(0)+.7152*Channel(2)+.0722*Channel(4);
        }
        foreach(var tone in new[]{"plain","go","gold","danger","hud","tab"}){
            var b=new Button();Plugin.Paint(b,tone:tone);
            var normal=Style(b,"normal");var focus=Style(b,"focus");
            Check(!focus.DrawCenter && focus.BorderWidthLeft>=2 && focus.BorderColor.Value!=normal.BorderColor.Value,"focus hides tone "+tone);
            var fills=new HashSet<string>();
            foreach(var state in new[]{"normal","hover","pressed","disabled","hover_pressed"}){
                var box=Style(b,state);
                var ink=(Color)b.Theme!.Values[state=="normal"?"Buttonfont_color":"Buttonfont_"+state+"_color"];
                Check((Light(ink.Value)+.05)/(Light(box.BgColor.Value)+.05)>=4.5,"low text contrast "+tone+state);
                Check(normal.ContentMarginLeft==box.ContentMarginLeft && normal.ContentMarginTop==box.ContentMarginTop,"button jumps "+state);
                if(state!="hover_pressed")Check(fills.Add(box.BgColor.Value),"indistinct state "+tone+state);
                else Check(box.BgColor.Value==Style(b,"pressed").BgColor.Value,"mouse press looks hovered");
            }
            b.Free();
        }
        Check(Style(Named(menu,"LanTab"),"pressed").BorderWidthBottom==3,"selected tab missing underline");
        Named(menu,"JoinLan").Click();var page=NativeUi.Top!;
        var address=Edit(page,"_address");var tools=Find(page,"粘贴邀请").GetParent<HBoxContainer>();
        Check(tools.GetChildren().Length==4 && address.Secret && !((StyleBoxFlat)address.Theme!.Values["LineEditfocus"]).DrawCenter,"join action grouping/input focus");
        Find(page,"显示 / 隐藏地址").Click();Check(!address.Secret && LanSession.Joins==0,"address toggle joined");
        var prompt=NativeUi.Confirm(page,"清空最近好友和连接？",new string('测',500),"清空");
        var modal=NativeUi.Top!;
        Check(World.Tree.Viewport.Focus==Find(modal,"取消") && Style(Find(modal,"清空"),"normal").BgColor.Value=="552d36","unsafe default action or tone");
        foreach(var layer in new[]{page,modal}){
            var frame=Field<Control>(layer,"_layout");
            foreach(var size in new[]{new Vector2(480,320),new Vector2(800,600),new Vector2(1280,720),new Vector2(1920,1080)}){
                layer.Size=size;
                Check(frame.Scale.X>0 && frame.Position.X>=0 && frame.Position.Y>=0 && frame.Position.X+frame.Size.X*frame.Scale.X<=size.X && frame.Position.Y+frame.Size.Y*frame.Scale.Y<=size.Y,"frame overflow");
                foreach(bool status in new[]{true,false}){
                    layer.Status.Visible=status;
                    Check(layer.Scroll.FollowFocus && layer.Scroll.Size.X==layer.Footer.Size.X && layer.Scroll.Position.Y+layer.Scroll.Size.Y+12<=(status?layer.Status.Position.Y:layer.Footer.Position.Y),"body covers status/footer");
                }
            }
        }
        Find(modal,"取消").Click();Node.Flush();Check(prompt.IsCompletedSuccessfully && !prompt.Result && NativeUi.Top==page,"prompt did not cancel");
        var notice=NativeUi.Confirm(page,"返回大厅？","尚未保存的设置将丢失。","返回");
        var small=NativeUi.Top!;var smallFrame=Field<Control>(small,"_layout");
        Check(smallFrame.Size==new Vector2(720,336) && small.Scroll.Position.Y+small.Scroll.Size.Y<small.Footer.Position.Y &&
              World.Tree.Viewport.Focus==Find(small,"取消"),"brief dialog size, bounds or focus");
        Find(small,"取消").Click();Node.Flush();Check(notice.IsCompletedSuccessfully && !notice.Result,"brief cancel");
        Cancel(menu,page);
        Pass("home columns, 6 button tones + contrast, join grouping, cancel-first danger dialog and resized forms/status/footer");
        menu.Free();Node.Flush();
    }

    static async Task HomeAndQuickFriends()
    {
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);
        var holder=menu.GetNode<Control>("LanCards/CardLayout");
        foreach(var name in new[]{"CreateLan","JoinLan","Settings","Reopen","History","Diagnostics"})
            Check(holder.HasNode(name),"missing home entry "+name);
        Check(!menu.HasNode("LanCoopPanel") && !menu.HasNode("LanHomeDiagnostics") && !menu.HasNode("RunSaveBrowser"),"hidden pages built on attach");
        Check(ModSyncWorkflow.Checks==0 && AdmissionTransport.Requests==0 && LanSession.Joins==0 && LanSession.Hosts==0,"attach performed network work");
        var quick=holder.GetNode<Control>("QuickFriends");
        var quickButtons=NativeUi.Walk(quick).OfType<Button>().ToArray();
        Check(quickButtons.Length==1,"unnamed recent connection was listed as a friend");
        Check(quickButtons[0].Text.Contains("好朋友") && !quickButtons[0].Text.Contains("friend.invalid") && !quickButtons[0].TooltipText.Contains("friend.invalid"),"quick friend leaked address");
        var texts=ControlTexts(holder);
        Check(texts.All(t=>!t.Contains("public.invalid") && !t.Contains("friend.invalid") && !t.Contains("other.invalid")),"home leaked configured public/host address");
        Check(texts.Any(t=>t.Contains("最近好友快捷加入")),"quick friend caption absent");
        var original=NativeUi.Walk(menu).ToArray();var handlers=SignalCount(menu);
        for(int i=0;i<500;i++)MultiplayerUi.Attach(menu);
        Check(original.SequenceEqual(NativeUi.Walk(menu)) && SignalCount(menu)==handlers,"unchanged attach rebuilt home or added handlers");
        Check(ModSyncWorkflow.Checks==0 && AdmissionTransport.Requests==0,"re-attach performed network work");
        Pass("compact home has create/join/settings/recent summary/save/diagnostics entries; quick friends hide addresses and unnamed connections; 500 re-attaches stable with zero network/page builds");

        // Explicit friend click opens the ordinary join page once and runs the normal checked join.
        quickButtons[0].Click();
        Check(menu.HasNode("LanCoopPanel"),"quick friend did not open join page");
        var page=menu.GetNode<NativePage>("LanCoopPanel");var owner=Owner(page);
        Check(Edit(page,"_address").Text=="friend.invalid:43334" && Edit(page,"_address").Secret,"quick join address not filled/secret");
        await WaitUntil(()=>LanSession.Joins==1,"quick join did not reach ordinary join");
        Check(ModSyncWorkflow.Checks==1 && AdmissionTransport.Requests==1 && LanSession.JoinedEndpoint==new Endpoint("friend.invalid",43334),"quick join bypassed normal check/admission");
        Node.Flush();Check(NativeUi.Top==null && !menu.HasNode("LanCoopPanel"),"successful quick join retained page");
        Check(ControlTexts(holder).All(t=>!t.Contains("public.invalid") && !t.Contains("friend.invalid")),"quick join leaked address into home");

        // Blocked join shows the reason and does not connect; Escape cancels cleanly.
        LanSession.JoinBlock="当前环境不可加入。";
        var after=NativeUi.Walk(holder.GetNode<Control>("QuickFriends")).OfType<Button>().Single();
        after.EmitPressed();Node.Flush();
        Check(LanSession.Joins==1 && menu.HasNode("LanCoopPanel"),"blocked quick join connected");
        page=menu.GetNode<NativePage>("LanCoopPanel");Check(Edit(page,"_address").Text=="friend.invalid:43334" && page.Status.Text=="当前环境不可加入。","blocked reason or address lost");
        Check(NativeUi.HandleInput(new InputEvent{Cancel=true}),"Escape not handled");Node.Flush();Check(NativeUi.Top==null && !menu.HasNode("LanCoopPanel"),"blocked page not closed");
        menu.Free();Node.Flush();

        Reset();LanSession.Settings.RecentFriends.Clear();
        var emptyMenu=NewMenu();MultiplayerUi.Attach(emptyMenu);
        var empty=emptyMenu.GetNode<Control>("LanCards/CardLayout");
        Check(empty.GetNode<Label>("QuickFriendsCaption").Text.Contains("加入房间后显示") &&
              !empty.GetNode<Label>("QuickFriendsNote").Visible,"first empty lobby suggests clicking a nonexistent friend");
        Check(empty.Size.Y==566 && !empty.GetNode<Control>("QuickFriends").Visible,"empty friend section left a large blank");
        LanSession.Settings.RecentFriends["friend.invalid:43334"]=new("好朋友",DateTimeOffset.Parse("2025-02-03T04:05:00Z"));
        MultiplayerUi.Attach(emptyMenu);
        Check(empty.Size.Y==672 && Named(empty,"QuickFriend0").Size.X==1124 && empty.GetNode<Control>("QuickFriends").Visible,"empty to one friend did not refit");
        LanSession.Settings.RecentFriends.Clear();MultiplayerUi.Attach(emptyMenu);Node.Flush();
        Check(empty.Size.Y==566 && !empty.GetNode<Control>("QuickFriends").GetChildren().Any(),"stale quick action retained");
        emptyMenu.Free();Node.Flush();
        // Friend list refresh is lazy and only rebuilds when metadata changes.
        Reset();menu=NewMenu();MultiplayerUi.Attach(menu);holder=menu.GetNode<Control>("LanCards/CardLayout");
        LanSession.Settings.RecentConnections.Add("new.invalid:45556");
        LanSession.Settings.RecentFriends["new.invalid:45556"]=new("新朋友",DateTimeOffset.Parse("2025-02-03T04:05:00Z"));
        menu.GetNode<Button>("LanCards/CardLayout/JoinLan").EmitPressed();Cancel(menu,NativeUi.Top!);
        var refreshed=NativeUi.Walk(holder.GetNode<Control>("QuickFriends")).OfType<Button>().ToArray();
        Check(refreshed.Length==2 && refreshed[1].Position.X+refreshed[1].Size.X==1124 && refreshed[0].Size.X+16==refreshed[1].Position.X,"quick friend space not shared");
        Check(refreshed.Length==2 && refreshed.Any(b=>b.Text.Contains("新朋友")) && refreshed.All(b=>!b.Text.Contains("new.invalid")),"friend refresh missed or leaked address");
        Check(holder.GetNode<Label>("QuickFriendsCaption").Text.Contains("仅本机昵称"),"quick friend caption lost after refresh");
        menu.Free();Node.Flush();
        Pass("quick join runs once through real check/admission, blocked join preserves reason with no connect, friend list refreshes only after metadata change");
    }
    static int SignalCount(Node node)=>new[]{node}.Concat(NativeUi.Walk(node)).Sum(n=>n is Control c?c.ControlSignals+(c is BaseButton b?b.PressedHandlers:0):n.NodeSignals);
    static void Cancel(Node menu,NativePage page)
    {
        Check(NativeUi.HandleInput(new InputEvent{Cancel=true}),"cancel not handled");Node.Flush();
        Check(NativeUi.Top==null && !menu.HasNode(page.Name),"cancel retained page");
    }

    static async Task Diagnostics()
    {
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);
        var diag=menu.GetNode<Button>("LanCards/CardLayout/Diagnostics");
        diag.Click();Node.Flush();
        Check(menu.HasNode("LanHomeDiagnostics"),"diagnostics page missing");
        var page=menu.GetNode<NativePage>("LanHomeDiagnostics");
        Check(NativeUi.Top==page && !page.Busy,"diagnostics not on top or busy on open");
        Check(ModSyncWorkflow.Checks==0 && AdmissionTransport.Requests==0 && LanSession.Joins==0 && LanSession.Saves==0,"diagnostics open performed network/save work");
        var texts=ControlTexts(page);
        Check(texts.All(t=>!t.Contains("public.invalid")),"diagnostics leaked public address on open");
        Check(texts.Any(t=>t.Contains("不自动探测外部主机")),"no-probe notice missing");
        Named(page,"DiagnosticsPreflight").Click();Node.Flush();
        var resultLabel=NativeUi.Walk(page).OfType<Label>().Single(l=>l.Name=="DiagnosticsResult");
        Check(resultLabel.Visible && resultLabel.Text.Contains("本机"),"local preflight not shown");
        Check(ModSyncWorkflow.Checks==0 && AdmissionTransport.Requests==0,"local preflight performed network work");
        var address=NativeUi.Walk(page).OfType<LineEdit>().Single(l=>l.Name=="DiagnosticsAddress");
        address.Text="bad address";
        Named(page,"DiagnosticsMods").Click();Node.Flush();
        Check(ModSyncWorkflow.Checks==0 && !page.Busy && page.Status.Text.Length>0 && !page.Status.Text.Contains("Exception"),"invalid address path wrong");
        address.Text="host.invalid:41234";
        ModSyncWorkflow.Handler=null;
        Named(page,"DiagnosticsMods").Click();
        await WaitUntil(()=>!page.Busy,"successful diagnostics mod check stuck");
        Check(ModSyncWorkflow.Checks==1 && page.Status.Text.Contains("通过") && AdmissionTransport.Requests==0 && LanSession.Joins==0,"diagnostics mod check did not use explicit check only");

        // Busy check cancelled by Escape, then page closes; no stale status overwrite.
        var gate=new TaskCompletionSource<bool>();CancellationToken captured=default;
        ModSyncWorkflow.Handler=token=>{captured=token;return gate.Task;};
        Named(page,"DiagnosticsMods").Click();
        Check(page.Busy && captured.CanBeCanceled,"diagnostics check not cancellable");
        diag.Click();Check(NativeUi.Walk(menu).OfType<NativePage>().Count()==1,"duplicate diagnostics page built");
        Check(NativeUi.HandleInput(new InputEvent{Cancel=true}),"busy Escape not handled");
        Check(captured.IsCancellationRequested && page.IsInsideTree(),"busy close did not cancel request or removed page early");
        gate.SetResult(true);
        await WaitUntil(()=>!page.Busy,"cancelled diagnostics check did not settle");
        Check(page.Status.Text.Contains("已取消"),"cancelled diagnostics check overwrote status: "+page.Status.Text);
        Check(NativeUi.HandleInput(new InputEvent{Cancel=true}),"second Escape not handled");Node.Flush();
        Check(NativeUi.Top==null && !menu.HasNode("LanHomeDiagnostics"),"diagnostics page did not close after cancel");
        Check(menu.GetChildren().All(n=>n.Name!="LanHomeDiagnostics"),"duplicate diagnostics node retained");

        // Identity change during check is rejected; technical exception maps to concise prompt and full log.
        diag.Click();Node.Flush();page=menu.GetNode<NativePage>("LanHomeDiagnostics");
        address=NativeUi.Walk(page).OfType<LineEdit>().Single(l=>l.Name=="DiagnosticsAddress");address.Text="host.invalid:41234";
        var identityGate=new TaskCompletionSource<bool>();ModSyncWorkflow.Handler=token=>identityGate.Task;
        Named(page,"DiagnosticsMods").Click();Check(page.Busy,"identity check not busy");
        LanSession.Settings.PlayerId++;identityGate.SetResult(true);
        await WaitUntil(()=>!page.Busy,"identity-change check stuck");
        Check(page.Status.Text.Contains("身份或配置档已变化") && !page.Status.Text.Contains("通过"),"identity-change result accepted");
        LanSession.Settings.PlayerId--;
        const string marker="SECRET_TECHNICAL_MARKER stackframe=42";
        ModSyncWorkflow.Handler=_=>Task.FromException<bool>(new Exception(marker));
        var originalError=Console.Error;using var errors=new StringWriter();
        try{Console.SetError(errors);Named(page,"DiagnosticsMods").Click();await WaitUntil(()=>!page.Busy,"failed mods check stuck");}
        finally{Console.SetError(originalError);}
        Check(page.Status.Text=="模组检查未完成：请核对地址、网络与双方版本后重试；详情已写入日志。","diagnostic technical prompt: "+page.Status.Text);
        Check(!page.Status.Text.Contains("SECRET") && errors.ToString().Contains(marker),"technical details not kept only in log");
        Named(page,"DiagnosticsBack").Click();Node.Flush();
        Check(NativeUi.Top==null && !menu.HasNode("LanHomeDiagnostics"),"diagnostics back failed");
        menu.Free();Node.Flush();
        Pass("diagnostics opens with zero probe/pages, local preflight stays local, invalid address refuses, explicit mod check/cancel/identity change/Escape lifecycle safe; technical exceptions concise in UI and full in log");
    }

    static async Task SettingsGroupsAndErrors()
    {
        Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);
        menu.GetNode<Button>("LanCards/CardLayout/Settings").EmitPressed();
        var page=menu.GetNode<NativePage>("LanCoopPanel");var owner=Owner(page);
        var labels=NativeUi.Walk(page).OfType<Label>().Select(l=>l.Text).ToArray();
        foreach(var section in new[]{"身份与网络","快捷键与聊天","队伍面板、缩放与备份","快速 SL 行为","模组与维护"})
            Check(labels.Contains(section),"missing settings group "+section);
        Check(Array.IndexOf(labels,"身份与网络")<Array.IndexOf(labels,"快捷键与聊天") &&
              Array.IndexOf(labels,"快捷键与聊天")<Array.IndexOf(labels,"队伍面板、缩放与备份") &&
              Array.IndexOf(labels,"队伍面板、缩放与备份")<Array.IndexOf(labels,"快速 SL 行为") &&
              Array.IndexOf(labels,"快速 SL 行为")<Array.IndexOf(labels,"模组与维护"),"settings group order wrong");
        Check(NativeUi.Walk(page).OfType<SpinBox>().Count()==2 && NativeUi.Walk(page).OfType<OptionButton>().Count()==1,"original numeric/option controls changed");
        Check(Field<UiAction>(owner,"_restore")!=null && Edit(page,"_chatKey").Text=="F6" && Edit(page,"_quickChat").Text.Contains("收到"),"new settings controls absent/defaults wrong");

        var panels=NativeUi.Walk(page).OfType<PanelContainer>().ToArray();
        Check(panels.Length>=8 && panels.All(p=>ReferenceEquals(p.Overrides["panel"],panels[0].Overrides["panel"])),"settings rebuilt row styles");
        var warning=NativeUi.Walk(page).OfType<Label>().Single(l=>l.Text.Contains("仅限可信队伍"));
        Check(!warning.ClipText && warning.AutowrapMode==TextServer.AutowrapMode.WordSmart &&
            warning.TextOverrunBehavior==TextServer.OverrunBehavior.NoTrimming,"auto-sized safety warning can collapse");
        Check(NativeUi.Walk(page).OfType<CheckButton>().All(c=>c.Theme!.Values.ContainsKey("CheckButtonfocus")),"toggle missing focus ring");
        var tabs=new TabBar();typeof(Plugin).GetMethod("StyleTabs",Flags)!.Invoke(null,[tabs]);
        Check(((StyleBoxFlat)tabs.Overrides["tab_selected"]).BorderWidthBottom==3 &&
            !((StyleBoxFlat)tabs.Overrides["tab_focus"]).DrawCenter,"save tabs lack separate selection/focus");tabs.Free();
        Pass("shared row skin, wrapping safety detail, toggle and save tab focus");
        int saves=LanSession.Saves;
        Edit(page,"_chatKey").Text="Ctrl+F8"; // conflicts with SL
        Find(page,"保存设置").Click();Node.Flush();
        Check(LanSession.Saves==saves && LanSession.Settings.ChatHotkey=="F6","conflicting chat hotkey saved");
        Check(page.Status.Text.Contains("快捷键冲突") && !page.Status.Text.Contains("Exception"),"chat conflict message not concise");
        Edit(page,"_chatKey").Text="F7";
        Edit(page,"_quickChat").Text="收到|收到";
        Find(page,"保存设置").Click();Node.Flush();
        Check(LanSession.Saves==saves && page.Status.Text.Contains("快捷语不能重复"),"duplicate quick chat saved or wrong prompt: "+page.Status.Text);
        Edit(page,"_quickChat").Text="收到|加油|等我|🦊";
        Edit(page,"_hudScale").Text="50";
        Find(page,"保存设置").Click();Node.Flush();
        Check(LanSession.Saves==saves && page.Status.Text.Contains("70–130"),"invalid HUD scale saved or wrong prompt: "+page.Status.Text);
        Edit(page,"_hudScale").Text="120";Edit(page,"_panelScale").Text="90";Field<CheckButton>(owner,"_autoCollapse").ButtonPressed=true;
        Find(page,"保存设置").Click();Node.Flush();
        Check(LanSession.Saves==saves+1 && LanSession.Settings.ChatHotkey=="F7","valid settings not saved: "+page.Status.Text);
        var written=File.ReadAllText(Path.Combine("sts2_lan_coop","crew.json"));
        using(var doc=JsonDocument.Parse(written)){
            var rootJson=doc.RootElement;
            Check(rootJson.GetProperty("HudScale").GetInt32()==120 && rootJson.GetProperty("PanelScale").GetInt32()==90 &&
                  rootJson.GetProperty("AutoCollapse").GetBoolean() && rootJson.GetProperty("QuickChat").GetString()=="收到|加油|等我|🦊" &&
                  rootJson.GetProperty("Backups").GetInt32()==5 && rootJson.GetProperty("Opacity").GetInt32()==90,"option groups not persisted: "+written);
        }
        Check(Plugin.HudScalePercent==120 && Plugin.PanelScalePercent==90 && Plugin.AutoCollapseEnabled && Plugin.QuickChatWords().SequenceEqual(new[]{"收到","加油","等我","🦊"}),"runtime options not applied");
        Check(LanSession.Settings.PlayerName=="界面测试" && LanSession.Settings.QuickReloadHotkey=="Ctrl+F8" && LanSession.Settings.HostPort==41234,"unrelated identity/network changed");
        Cancel(menu,page);

        // Real production host failure: concise actionable Chinese on screen, technical marker in log only.
        Reset();menu=NewMenu();MultiplayerUi.Attach(menu);
        menu.GetNode<Button>("LanCards/CardLayout/CreateLan").EmitPressed();page=menu.GetNode<NativePage>("LanCoopPanel");
        const string marker="SECRET_TECHNICAL_MARKER stackframe=42";
        LanSession.HostHandler=(_,_)=>Task.FromException(new InvalidOperationException(marker));
        var originalError=Console.Error;using var errors=new StringWriter();
        try{Console.SetError(errors);Find(page,"创建房间").Click();await WaitUntil(()=>!page.Busy,"host failure stuck");}
        finally{Console.SetError(originalError);}
        Check(page.Status.Text=="建房未完成：请检查 UDP 端口、存档与模组后重试；详情已写入日志。","host failure prompt: "+page.Status.Text);
        Check(!page.Status.Text.Contains("SECRET") && errors.ToString().Contains(marker) && errors.ToString().Contains("InvalidOperationException"),"host failure technical detail not logged or leaked");
        Cancel(menu,page);
        LanSession.HostHandler=null;
        menu.Free();Node.Flush();
        Pass("settings groups/order preserve original controls; chat hotkey/quick chat/independent scales/auto-collapse validated atomically and persisted; technical errors concise on screen with full details in log");
    }

    static async Task InviteGeneration()
    {
        Reset();var settings=LanSession.Settings;settings.ExternalEndpoint="public.invalid:45555";
        var host=new NetHost();LanSession.HostedService=host;
        InvitePanel.AddressSource=()=>[new LocalAddress("WAN",FixtureIp.Wan,false),new LocalAddress("eth0",FixtureIp.Lan,false)];
        var root=new Control{Name="Lobby"};World.Tree.Root.AddChild(root);
        DisplayServer.Clipboard="sentinel";
        InvitePanel.Show(root,host,settings);
        Check(DisplayServer.Clipboard=="sentinel","show overwrote clipboard");
        Check(root.HasNode("LanCoopInvite") && root.HasNode("LanInviteAuto"),"auto invite controls missing");
        var auto=Named(root,"LanInviteAuto");var entry=Named(root,"LanCoopInvite");
        Check(auto.TooltipText.Contains("邀请已生成") && auto.TooltipText.Contains("不写入剪贴板"),"auto invite not marked generated: "+auto.TooltipText);
        Check(ControlTexts(root).All(t=>!t.Contains("public.invalid")),"show leaked public address");
        auto.Click();
        var copied=DisplayServer.Clipboard;
        Check(copied.Contains(FixtureIp.Lan+":41234") && copied.Contains("LAN") && !copied.Contains("public.invalid"),"auto copy wrong invite: "+copied);
        var parsed=RoomInvite.Parse(copied);
        Check(parsed==new Endpoint(FixtureIp.Lan,41234),"copied invite not parseable");
        host.Drop();Node.Flush();
        Check(!root.HasNode("LanCoopInvite") && !root.HasNode("LanInviteAuto"),"disconnect retained invite controls");
        root.Free();

        // No LAN address: never fall back to public or overwrite clipboard.
        var rootNoLan=new Control{Name="Lobby2"};World.Tree.Root.AddChild(rootNoLan);
        var hostNoLan=new NetHost();LanSession.HostedService=hostNoLan;InvitePanel.AddressSource=()=>[];
        DisplayServer.Clipboard="sentinel";
        InvitePanel.Show(rootNoLan,hostNoLan,settings);
        Check(DisplayServer.Clipboard=="sentinel" && Named(rootNoLan,"LanInviteAuto").TooltipText.Contains("未读到"),"no-LAN invite leaked or wrong hint");
        Named(rootNoLan,"LanInviteAuto").Click();
        Check(DisplayServer.Clipboard=="sentinel","no-LAN auto copy fell back to public/clipboard");
        InvitePanel.AddressSource=()=>[new LocalAddress("WAN",FixtureIp.Wan,false)];
        Named(rootNoLan,"LanInviteAuto").Click();
        Named(rootNoLan,"LanCoopInvite").Click();Node.Flush();
        var empty=rootNoLan.GetNode<NativePage>("LanInviteDetails");
        var options=NativeUi.Walk(empty).OfType<OptionButton>().ToArray();
        foreach(var mode in new[]{0,1,0}){
            options[0].SelectAndNotify(mode);
            Check(options[1].Items.Count==0,"public adapter shown in LAN/VPN fallback");
            Find(empty,"复制完整邀请").Click();Find(empty,"复制连接地址").Click();
            Check(DisplayServer.Clipboard=="sentinel","public-only adapter copied");
        }
        hostNoLan.Drop();Node.Flush();rootNoLan.Free();

        // Full panel defaults to LAN, hides saved public until explicit public selection.
        var rootPage=new Control{Name="Lobby3"};World.Tree.Root.AddChild(rootPage);
        var hostPage=new NetHost();LanSession.HostedService=hostPage;InvitePanel.AddressSource=()=>[new LocalAddress("WAN",FixtureIp.Wan,false),new LocalAddress("eth0",FixtureIp.Lan,false)];
        DisplayServer.Clipboard="sentinel";
        InvitePanel.Show(rootPage,hostPage,settings);
        Named(rootPage,"LanCoopInvite").Click();Node.Flush();
        var page=rootPage.GetNode<NativePage>("LanInviteDetails");
        var modes=NativeUi.Walk(page).OfType<OptionButton>().ToArray();
        Check(modes.Length==2 && modes[0].Selected==0,"invite page auto-selected public mode");
        Check(modes[1].Items.Count==1 && modes[1].Items.Single().Contains(FixtureIp.Lan),"public-first address shown");
        var external=NativeUi.Walk(page).OfType<LineEdit>().Single();
        Check(external.Text=="" && !external.Visible,"saved public address shown before explicit selection");
        Check(ControlTexts(page).All(t=>!t.Contains("public.invalid")),"invite page leaked public address on open");
        Check(DisplayServer.Clipboard=="sentinel","opening invite page overwrote clipboard");
        Find(page,"复制完整邀请").Click();
        Check(DisplayServer.Clipboard.Contains(FixtureIp.Lan+":41234") && !DisplayServer.Clipboard.Contains("public.invalid"),"default copy not LAN");
        DisplayServer.Clipboard="sentinel";
        modes[0].SelectAndNotify(2);
        Check(external.Visible && external.Text=="public.invalid:45555","explicit public mode did not reveal saved endpoint");
        Check(DisplayServer.Clipboard=="sentinel","selecting mode overwrote clipboard");
        Find(page,"复制公网邀请").Click();
        Check(DisplayServer.Clipboard.Contains("public.invalid:45555") && DisplayServer.Clipboard.Contains("0.8.18"),"explicit public copy wrong: "+DisplayServer.Clipboard);
        Check(LanSession.Saves>=1 && LanSession.Settings.ExternalEndpoint=="public.invalid:45555","explicit public copy did not persist endpoint");
        Find(page,"返回").Click();Node.Flush();Check(NativeUi.Top==null,"invite page did not close");
        hostPage.Drop();rootPage.Free();Node.Flush();await Task.CompletedTask;
        Pass("public-only blocked (auto, full, address), public-first filtered; host success auto-generates LAN invite with no clipboard write; public address hidden until explicit selection; public never used as fallback; disconnect cleans controls; explicit copies persist only on click");
    }

    static async Task LayoutBoundaries()
    {
        var wait=new NativePage{Heading="快速 SL",Dialog=true,Waiting=true};
        World.Tree.Root.AddChild(wait);
        var plaque=wait.Plaque!;var frame=plaque.Frame;
        var line=NativeUi.Label(wait.Body,"等待队友",24);
        var cancel=new UiAction(wait.Footer,"取消",()=>{});
        foreach(var (w,h) in new[]{(480,320),(800,600),(1280,720),(1920,1080),(3840,2160)}){
            wait.Size=new(w,h);
            foreach(var show in new[]{false,true,false,true}){
                line.Text=show?new string('名',24)+" · 已等待 149 秒":"正在核验保存点……";
                plaque.SetAction(show);
                var end=wait.Scroll.Position.Y+wait.Scroll.Size.Y;
                Check(frame.Size.X==648 && frame.Size.Y==(show?308:224) && wait.Footer.Visible==show &&
                    frame.Position.X>=0 && frame.Position.Y>=0 && Math.Abs(frame.Position.X*2+frame.Size.X*frame.Scale.X-w)<.1 &&
                    Math.Abs(frame.Position.Y*2+frame.Size.Y*frame.Scale.Y-h)<.1,"wait outline not centered");
                Check(end+16<=(show?wait.Footer.Position.Y:frame.Size.Y) && (!show || wait.Footer.Position.Y+wait.Footer.Size.Y<frame.Size.Y) &&
                    cancel.Node.IsVisibleInTree()==show,"wait footer clipped or left active");
            }
        }
        wait.Free();Node.Flush();
        Check(NativeUi.Top==null,"wait page retained input");
        Pass("compact wait plaque centered; no empty footer, action collision or retained modal");
        foreach(var (w,h) in new[]{(800,600),(1280,720),(1366,768),(1920,1080),(2560,1080),(3840,2160)})
        foreach(int percent in new[]{80,100,120})
        {
            var (x,y,s)=CrewLayout.Fit(w,h,1220,672,116,110,percent);
            Check(s>0 && x>=0 && y>=0 && x+1220*s<=w+0.01f && y+672*s<=h-110+0.01f,"panel scale overflow");
            if(percent==120 && w==3840)Check(s>CrewLayout.Fit(w,h,1220,672,116,110,100).Scale,"4K panel scale had no effect");
        }
        await Task.CompletedTask;
        Pass("panel independent scaling stays within bounds across resolutions and actually scales where room permits");
    }
}
