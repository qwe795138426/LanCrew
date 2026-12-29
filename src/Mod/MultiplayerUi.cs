using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform.Steam;
using Sts2LanCoop.Core;
using Crew=LanCrew.Plugin;

namespace Sts2LanCoop.Mod;

internal static class MultiplayerUi
{
    private sealed record View(Action Refresh);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NMultiplayerSubmenu,View> Views=new();
    internal static void Attach(NMultiplayerSubmenu menu)
    {
        if(Views.TryGetValue(menu,out var view)){view.Refresh();return;}
        if(menu.HasNode("LanMenuTabs"))return;
        long started=System.Diagnostics.Stopwatch.GetTimestamp();
        ModSyncInventory.CaptureStartup();
        var scanAt=System.Diagnostics.Stopwatch.GetTimestamp();
        // Recover only the LAN working slot.
        try{RunStorage.RecoverMultiplayerSlot();}catch(Exception ex){UiError.Log("存档恢复待处理",ex);NativeUi.Notice(menu,"存档恢复待处理",UiError.ForUser(ex,"存档恢复未完成：请稍后在存档管理中重试；详情已写入日志。"));}
        var checkedAt=System.Diagnostics.Stopwatch.GetTimestamp();
        var original=menu.GetNode<Control>("ButtonContainer");
        var tabs=new HBoxContainer{Name="LanMenuTabs",Size=new Vector2(620,62)};
        tabs.AddThemeConstantOverride("separation",14);
        var cards=new Control{Name="LanCards",MouseFilter=Control.MouseFilterEnum.Ignore};
        cards.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var holder=new Control{Name="CardLayout",Size=new Vector2(1220,690)};cards.AddChild(holder);
        var rim=Crew.Stone(holder,0,"14242e",Crew.Brass,36);
        var panel=Crew.Stone(holder,7,"132633","405663",31);
        Crew.Divider(holder,610,482,562);
        void Label(string name,string text,int size,int x,int y,int width,int height,bool heading=false)
        {
            var l=NativeUi.Label(holder,text,size,heading);l.Name=name;l.ClipText=true;
            l.Position=new Vector2(x,y);l.Size=new Vector2(width,height);
            l.MaxLinesVisible=height>=76?2:1;l.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
        }
        Label("Heading","同行 · 直连大厅",40,48,26,700,64,true);
        Label("Build",$"LAN Crew  {Crew.Version}     ·     {GameBuild.Version}",22,815,44,365,40);
        Label("HostInfo","",22,48,94,1120,42);
        Button Card(string name,string title,string glyph,string hint,int x,Action action)
        {
            var block=new Panel{Position=new Vector2(x,142),Size=new Vector2(359,198),MouseFilter=Control.MouseFilterEnum.Ignore};
            var tile=Crew.Plate("1d3543","49606a");tile.CornerDetail=1;tile.SetCornerRadiusAll(16);
            block.AddThemeStyleboxOverride("panel",tile);holder.AddChild(block);
            Label(name+"Hint",hint,22,x+20,156,319,76);
            holder.GetNode<Label>(name+"Hint").HorizontalAlignment=HorizontalAlignment.Center;
            var button=new UiAction(holder,title,action,name,glyph,"go",26).Node;
            button.Position=new Vector2(x+20,256);button.Size=new Vector2(319,66);return button;
        }
        Label("QuickFriendsCaption","最近好友快捷加入 · 仅本机昵称，不显示地址",22,48,498,1124,36,true);
        var quickHost=new Control{Name="QuickFriends",Position=new Vector2(48,546),Size=new Vector2(1124,56),MouseFilter=Control.MouseFilterEnum.Ignore};holder.AddChild(quickHost);
        Label("QuickFriendsNote","选择好友后先检查房间，再尝试加入。此处不显示地址。",19,48,618,1124,34);
        var labelsAt=System.Diagnostics.Stopwatch.GetTimestamp();
        var create=Card("CreateLan","创建房间","users","2–4 人合作\n建房后自动生成邀请",48,()=>LanPanel.Open(menu,LanPage.Create));
        var join=Card("JoinLan","加入房间","send","粘贴邀请或输入地址\n查看角色与模组要求",430,()=>LanPanel.Open(menu,LanPage.Join));
        Card("Settings","联机设置","settings-2","端口、邀请与快速 SL\n面板、聊天与自动备份",812,()=>LanPanel.Open(menu,LanPage.Settings));
        Label("ContinueLan","最近对局  ·  暂无可续玩的保存点",22,48,354,1120,42,true);
        Vector2? fitted=null;int fittedScale=0;
        string? friendsKey=null; // The first empty list still has to paint its empty state.
        void RefreshFriends(LanSettings settings){
            var friends=settings.RecentConnections.Select(a=>(Address:a,Friend:settings.RecentFriends.GetValueOrDefault(a))).Where(x=>x.Friend!=null).Take(5).ToArray();
            var key=string.Join("\n",friends.Select(x=>x.Address+"|"+x.Friend!.HostName+"|"+x.Friend.Joined.UtcTicks));
            if(key==friendsKey)return;
            friendsKey=key;
            foreach(var child in quickHost.GetChildren()){quickHost.RemoveChild(child);child.QueueFree();}
            bool hasFriends=friends.Length!=0;
            quickHost.Visible=hasFriends;
            holder.GetNode<Label>("QuickFriendsNote").Visible=hasFriends;
            int height=hasFriends?672:566;
            holder.Size=rim.Size=new(1220,height);panel.Size=new(1206,height-14);
            fitted=null;Fit();
            holder.GetNode<Label>("QuickFriendsCaption").Text=friends.Length==0?"最近好友快捷加入 · 加入房间后显示":"最近好友快捷加入 · 仅本机昵称，不显示地址";
            for(int i=0;i<friends.Length;i++){
                var (address,friend)=friends[i];
                var button=new UiAction(quickHost,$"{friend!.HostName} · {friend.Joined.ToLocalTime():MM-dd}",()=>LanPanel.OpenRecent(menu,address),"QuickFriend"+i,"send","plain",20).Node;
                button.TooltipText=$"{friend.HostName} · {friend.Joined.ToLocalTime():MM-dd HH:mm} · 检查并加入";
                var width=(1124-16*(friends.Length-1))/(float)friends.Length;
                button.Position=new Vector2(i*(width+16),0);button.Size=new Vector2(width,56);
            }
        }
        void Refresh(){
            var settings=LanSession.Settings;
            holder.GetNode<Label>("HostInfo").Text=$"{settings.PlayerName}    ·    UDP {settings.HostPort}    ·    "+(string.IsNullOrWhiteSpace(settings.ExternalEndpoint)?"局域网直连":"已设置公网邀请");
            RefreshFriends(settings);
        }
        void PageClosed(Node node){if(node is NativePage && GodotObject.IsInstanceValid(holder)&&!menu.IsQueuedForDeletion()){Refresh();Fit();}}
        var initial=true;
        void Fit(){
            var size=menu.Size;var percent=Crew.PanelScalePercent;
            if(fitted==size && fittedScale==percent)return;fitted=size;fittedScale=percent;
            var bar=Math.Min(1,Math.Min(size.X/780,size.Y/800));
            tabs.Scale=Vector2.One*bar;tabs.Position=new Vector2((size.X-620*bar)/2,26*bar);
            var (x,y,scale)=CrewLayout.Fit(size.X,size.Y,holder.Size.X,holder.Size.Y,116*bar,110*bar,percent);
            holder.Scale=Vector2.One*scale;holder.Position=new Vector2(x,y);
        }
        var signals=new TreeSignal(()=>{
            // Re-entry can precede the frame's deletion queue. Drop the retired page
            // before the lobby's children enter again; do not mutate siblings during exit.
            if(menu.GetNodeOrNull<NativePage>("LanCoopPanel") is {} old && old.IsQueuedForDeletion())menu.RemoveChild(old);
            cards.VisibilityChanged+=Refresh;menu.ChildExitingTree+=PageClosed;menu.Resized+=Fit;Refresh();Fit();},
            ()=>{cards.VisibilityChanged-=Refresh;menu.ChildExitingTree-=PageClosed;menu.Resized-=Fit;});
        menu.TreeEntered+=signals.Attach;menu.TreeExiting+=signals.Detach;
        UiAction? steam=null,lan=null;
        bool? selectedLocal=null;
        void Mark(bool local){steam!.Node.SetPressedNoSignal(!local);lan!.Node.SetPressedNoSignal(local);}
        void RestoreTabs()=>Mark(selectedLocal==true);
        void Switch(bool local)
        {
            if(!initial&&(NativeUi.Top!=null || LanSession.Active))local=selectedLocal!.Value;
            else local|=!SteamInitializer.Initialized;
            // Toggle buttons change state before Pressed. Restore the actual selection
            // even on a re-press or a blocked switch, without saving or moving focus.
            Mark(local);
            if(selectedLocal==local)return;
            selectedLocal=local;original.Visible=!local;cards.Visible=local;
            if(!initial){
                LanSession.Settings.PreferLanMenu=local;
                try{LanSession.Save();}catch(Exception ex){UiError.Log("菜单偏好未保存",ex);NativeUi.Notice(menu,"菜单偏好未保存",UiError.ForUser(ex,"菜单偏好未保存：请检查配置目录权限后重试；详情已写入日志。"));}
            }
            if(!initial && menu.IsVisibleInTree() && NativeUi.Top==null)NativeUi.FocusPage(menu,local?(create.Disabled?join:create):steam!.Node);
        }
        lan=new UiAction(tabs,"局域网 / 直连",()=>Switch(true),"LanTab",tone:"tab",onModalBlocked:RestoreTabs);
        steam=new UiAction(tabs,SteamInitializer.Initialized?"Steam 好友":"Steam 未连接",()=>Switch(false),"SteamTab",tone:"tab",onModalBlocked:RestoreTabs);
        lan.Node.ToggleMode=steam.Node.ToggleMode=true;steam.Disabled=!SteamInitializer.Initialized;
        steam.Node.TooltipText=steam.Disabled?"通过 Steam 启动并登录后可用":"使用原版好友联机";
        create.Disabled=LanCapability.HostBlockReason!=null;
        Switch(CrewLayout.Local(SteamInitializer.Initialized,LanSession.Settings.PreferLanMenu));initial=false;
        var cardsAt=System.Diagnostics.Stopwatch.GetTimestamp();
        menu.AddChild(tabs);menu.AddChild(cards);signals.Attach();
        var attachedAt=System.Diagnostics.Stopwatch.GetTimestamp();
        Crew.Menu(menu);
        var actionsAt=System.Diagnostics.Stopwatch.GetTimestamp();
        NativeUi.FocusPage(menu,selectedLocal==true?(create.Disabled?join:create):steam.Node);
        Views.Add(menu,new View(Refresh));
        var finished=System.Diagnostics.Stopwatch.GetTimestamp();
        var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(started,finished);
        GD.Print($"[LanCrew] Multiplayer menu attach {elapsed.TotalMilliseconds:F1} ms, queue inventory {System.Diagnostics.Stopwatch.GetElapsedTime(started,scanAt).TotalMilliseconds:F1} ms, lease {System.Diagnostics.Stopwatch.GetElapsedTime(scanAt,checkedAt).TotalMilliseconds:F1} ms, labels {System.Diagnostics.Stopwatch.GetElapsedTime(checkedAt,labelsAt).TotalMilliseconds:F1} ms, cards {System.Diagnostics.Stopwatch.GetElapsedTime(labelsAt,cardsAt).TotalMilliseconds:F1} ms, attach {System.Diagnostics.Stopwatch.GetElapsedTime(cardsAt,attachedAt).TotalMilliseconds:F1} ms, actions {System.Diagnostics.Stopwatch.GetElapsedTime(attachedAt,actionsAt).TotalMilliseconds:F1} ms, focus {System.Diagnostics.Stopwatch.GetElapsedTime(actionsAt,finished).TotalMilliseconds:F1} ms, controls={NativeUi.Walk(cards).OfType<Control>().Count()+NativeUi.Walk(tabs).OfType<Control>().Count()+2}");
    }
}

[HarmonyPatch(typeof(NMultiplayerSubmenu),"get_InitialFocusedControl")]
internal static class LanInitialFocus
{
    private static void Postfix(NMultiplayerSubmenu __instance,ref Control __result)
    {
        if(__instance.GetNodeOrNull<Control>("LanCards/CardLayout") is not {} holder || !holder.GetParent<Control>().Visible)return;
        __result=holder.GetNode<Control>(CrewLayout.Initial(true,LanCapability.HostBlockReason==null));
    }
}
