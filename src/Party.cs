using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Runs;
using System.Text;
namespace LanCrew;
public static partial class Plugin
{
    internal sealed class Traffic {
        readonly Queue<(ulong Id,string Text,bool Relay)> inbox=new();
        readonly Dictionary<ulong,(string Text,long At)> stats=new();
        readonly Dictionary<ulong,NetworkHealth> links=new();
        readonly Dictionary<ulong,object> sources=new();
        readonly Dictionary<ulong,(string Text,long At)> causes=new();
        readonly Dictionary<ulong,ulong> heartbeats=new();
        public void ObserveNative(MegaCrit.Sts2.Core.Multiplayer.Game.INetGameService? service,ConnectionStats sample,long now,bool heartbeat,ulong? previousReceipt){
            if(!CurrentSample(service,sample))return;
            lock(stats){
                // Compare with the prefix's receipt, not just the monitor's possibly empty cache.
                if(heartbeat && (sample.LastReceivedTime is not {} receipt || previousReceipt is {} before && receipt<=before || sample.PingMsec is not (>0 and <=60000)))return;
                if(!MakeRoom(sample.PeerId,now))return;
                Bind(sample.PeerId,sample);
                // Postfix can also run for a rejected/duplicate response. Only new native receipts prove liveness.
                if(heartbeat){
                    if(sample.LastReceivedTime is not {} stamp || heartbeats.TryGetValue(sample.PeerId,out var last) && stamp<=last)return;
                    if(heartbeats.Count>=8 && !heartbeats.ContainsKey(sample.PeerId))return;
                    heartbeats[sample.PeerId]=stamp;
                }
                Observe(sample.PeerId,sample.PingMsec,sample.PacketLoss,now,heartbeat);
            }
        }
        void Bind(ulong id,object source){
            lock(stats){
                // Binding is allowed only for the current native instance, including before its first heartbeat.
                if(sources.TryGetValue(id,out var old)?!ReferenceEquals(old,source):links.GetValueOrDefault(id)?.Disconnected==true)Forget(id);
                if(sources.Count<8 || sources.ContainsKey(id))sources[id]=source;
            }
        }
        // Reclaim the oldest departed slot first; roster/disconnect events never evict a live curve.
        bool MakeRoom(ulong id,long? now=null){
            if(links.ContainsKey(id) || links.Count<8)return true;
            ulong? departed=null;long oldest=long.MaxValue;
            foreach(var pair in links)if(pair.Value.Disconnected){
                var at=causes.TryGetValue(pair.Key,out var cause)?cause.At:long.MinValue;
                if(departed==null || at<oldest){departed=pair.Key;oldest=at;}
            }
            if(departed is {} gone){Forget(gone);return true;}
            if(now is {} time)foreach(var pair in links)if(!pair.Value.Quality.Fresh(time)){Forget(pair.Key);return true;}
            return false;
        }
        public void Observe(ulong id,double rtt,double loss,long now,bool heartbeat){
            lock(stats){
                if(!links.TryGetValue(id,out var link)){
                    if(!MakeRoom(id,now))return;
                    links[id]=link=new();
                }
                link.Observe(rtt,loss,now,heartbeat);
            }
        }
        KeyValuePair<ulong,NetworkHealth> Worst(long now){
            KeyValuePair<ulong,NetworkHealth> worst=default;
            foreach(var pair in links){
                if(pair.Value.Disconnected)continue; // Departed peers are notices, not current graph candidates.
                var view=pair.Value.View(now);var old=worst.Value?.View(now)??default;
                if(worst.Value==null || view.Priority>old.Priority || view.Priority==old.Priority &&
                    (view.Issue>old.Issue || view.Issue==old.Issue && (view.Quality.Rtt??0)>(old.Quality.Rtt??0)))worst=pair;
            }
            return worst;
        }
        public NetworkView? Snapshot(long now,ulong? id=null){
            lock(stats)return (id.HasValue?links.GetValueOrDefault(id.Value):Worst(now).Value)?.View(now);
        }
        public void Expect(IEnumerable<ulong> peers){
            lock(stats)foreach(var id in peers)if(!links.ContainsKey(id) && MakeRoom(id))links[id]=new();
        }
        public void ExpectHost(){lock(stats)if(!links.ContainsKey(1) && MakeRoom(1))links[1]=new();}
        NetworkView? SummaryView(long now){
            lock(stats){
                // Keep a short native-disconnect notice without pinning the graph to a departed slot.
                foreach(var cause in causes.Values)if(now-cause.At is >=0 and <15000)
                    return new NetworkView(default,NetworkPhase.Disconnected,NetworkIssue.None);
                return Worst(now).Value?.View(now);
            }
        }
        static (string text,string color) FormatSummary(NetworkView? view)=>view is {} v?(v.Title,v.Color):("待采样","bdcbc7");
        public (string text,string color) Summary(long now)=>FormatSummary(SummaryView(now));
        internal (string Caption,string Ink)? Caption(ref FrameLoad load,string? room,long now,int unread){
            var view=SummaryView(now);
            if(!load.CaptionDue(room,now,view,unread))return null;
            var (delay,ink)=FormatSummary(view);
            return (HudFeedback.ChatTitle("同行 · "+delay,unread),ink);
        }
        public int History(Span<NetworkPoint> target,long now,out ulong id){
            lock(stats){var worst=Worst(now);id=worst.Key;return worst.Value?.CopyHistory(target,now)??0;}
        }
        public void Disconnect(ulong id,string cause,long now){
            lock(stats){
                if(!links.TryGetValue(id,out var link)){
                    if(!MakeRoom(id))return;
                    links[id]=link=new();
                }
                link.Disconnect();causes[id]=(cause,now);
            }
        }
        public int Slowest(HashSet<ulong> peers,long now){
            lock(stats){
                var limit=6;
                foreach(var id in peers)if(id!=1){
                    var view=links.GetValueOrDefault(id)?.View(now)??default;
                    var pace=view.Quality.Pace(now);
                    // The last RTT remains visible after silence starts, but is
                    // no longer evidence for a fast burst. Keep stricter limits.
                    if(view.Phase==NetworkPhase.Silent)pace=Math.Min(2,pace);
                    limit=Math.Min(limit,pace);
                }
                return limit;
            }
        }
        readonly Dictionary<ulong,long> sent=new();
        public bool Receive(ulong id,bool relay,ReadOnlyMemory<byte> payload){
            if(payload.Length is 0 or >420||(!relay&&id!=1))return false;
            lock(inbox){
                if(inbox.Count>=24)return false;
                var text=Clean(Encoding.UTF8.GetString(payload.Span));
                if(text.Length==0)return false;
                inbox.Enqueue((id,text,relay));return true;
            }
        }
        int silent;
        public void SuppressPending(){lock(inbox)silent=inbox.Count;}
        public bool Next(out (ulong Id,string Text,bool Relay) message,out bool preview){
            lock(inbox){
                preview=silent==0;
                if(!preview)silent--;
                return inbox.TryDequeue(out message);
            }
        }
        public bool Read(out (ulong Id,string Text,bool Relay) message)=>Next(out message,out _);
        public void Forget(ulong id){lock(stats){stats.Remove(id);links.Remove(id);sources.Remove(id);causes.Remove(id);heartbeats.Remove(id);}}
        public void Record(ulong id,string text,long now){
            lock(stats){if(stats.Count<8||stats.ContainsKey(id))stats[id]=(text,now);}
        }
        public KeyValuePair<ulong,(string Text,long At)>[] Live(long now){
            lock(stats){
                foreach(var (id,value) in stats)if(now-value.At>=8000)stats.Remove(id);
                return stats.Where(p=>!links.ContainsKey(p.Key)).Concat(links.Where(p=>!p.Value.Disconnected || causes.TryGetValue(p.Key,out var notice) && now-notice.At is >=0 and <15000)
                    .Select(p=>new KeyValuePair<ulong,(string Text,long At)>(p.Key,
                    (causes.TryGetValue(p.Key,out var cause)?cause.Text+"\n"+p.Value.View(now).Detail:p.Value.View(now).Detail,p.Value.Quality.At))))
                    .OrderBy(p=>p.Key).ToArray();
            }
        }
        // Called on the HUD thread after checking the current roster.
        public bool CanRelay(ulong id,long now){
            if(sent.TryGetValue(id,out var last)&&now-last<700)return false;
            if(sent.Count>=8){
                foreach(var (peer,at) in sent)if(now-at>=700)sent.Remove(peer);
                if(sent.Count>=8)return false;
            }
            sent[id]=now;return true;
        }
    }
    internal static ChatWire.Inbox ChatInbox {get;private set;}=new();
    internal static bool ChatEditing {get;private set;}
    static LineEdit? chatEditor;
    internal sealed class ChatControls(Func<string> shortcut, Func<bool> canFocus, Action<bool> pressSilently,
        Action<bool> show, Action focus){
        public void Toggle(bool open){
            pressSilently(open);
            show(open);
        }
        public bool OnKey(Key physical,Key logical,bool pressed,bool echo,bool ctrl,bool alt,bool shift){
            if(!pressed || echo)return false;
            var code=physical==Key.None?logical:physical;
            if(code<Key.F1 || code>Key.F12)return false;
            ReloadShortcut? binding;
            try{binding=ReloadShortcut.Parse(shortcut());}catch(InvalidDataException){return false;}
            if(binding==null || (long)code-(long)Key.F1+1!=binding.FunctionKey || ctrl!=binding.Ctrl ||
                alt!=binding.Alt || shift!=binding.Shift || !canFocus())return false;
            Toggle(true);focus();return true;
        }
    }
    static ChatControls? chatControls;
    internal static bool ChatInput(InputEvent e){
        if(e is not InputEventKey key)return false;
        if(!ChatEditing){
            if(chatControls?.OnKey(key.PhysicalKeycode,key.Keycode,key.Pressed,key.Echo,key.CtrlPressed,key.AltPressed,key.ShiftPressed)!=true)return false;
            chatEditor!.GetViewport().SetInputAsHandled();return true;
        }
        if(!GodotObject.IsInstanceValid(chatEditor))return false;
        if(key is {Keycode:Key.Escape,Pressed:true,Echo:false}){
            chatEditor!.GetViewport().SetInputAsHandled();chatEditor.ReleaseFocus();
        }
        // Keep editing and IME events available to Godot's GUI pass.
        return true;
    }
    static volatile Traffic traffic=new();
    static CanvasLayer? hud;
    static string Name(ulong id)=>AdmissionTransport.Name(id)??(id==1?"房主":"队友");
    static readonly string[] hudInkNames=["font_color","font_hover_color","font_pressed_color","font_hover_pressed_color","icon_normal_color"];
    internal static void ForgetNetwork(ulong id)=>traffic.Forget(id);
    internal static NetworkView? NetworkSnapshot(ulong? id=null)=>traffic.Snapshot(System.Environment.TickCount64,id);
    internal static void DisconnectNetwork(ulong id,MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo error){
        var sample=NetworkSnapshot(id);
        var now=System.Environment.TickCount64;
        traffic.Disconnect(id,"原生连接已结束。",now); // Diagnosis failure cannot leave a live advisory state.
        var cause=Sts2LanCoop.Mod.NetworkDiagnosis.Describe(error,sample);
        traffic.Disconnect(id,cause,now);
        Console.WriteLine("[LanCrew Net] "+cause); // Fixed vocabulary only; never native debug text or addresses.
    }
    internal static bool CurrentSample(MegaCrit.Sts2.Core.Multiplayer.Game.INetGameService? service,ConnectionStats sample){
        try {return service is {IsConnected:true} &&
            (service is not MegaCrit.Sts2.Core.Multiplayer.Game.INetHostGameService host || host.NetHost?.ConnectedPeerIds.Contains(sample.PeerId)==true) &&
            ReferenceEquals(service.GetStatsForPeer(sample.PeerId),sample);}
        catch {return false;} // Advisory sampling must not interrupt the native heartbeat callback during teardown.
    }
    internal static int Slowest(HashSet<ulong> peers)=>traffic.Slowest(peers,System.Environment.TickCount64);
    internal static void SampleBefore(ConnectionStats __instance,out ulong? __state)=>__state=__instance.LastReceivedTime;
    static void Sample(ConnectionStats __instance,System.Reflection.MethodBase __originalMethod,ulong? __state) {
        var current=traffic;
        if(hud is null || !Active)return;
        current.ObserveNative(ChatWire.Service,__instance,System.Environment.TickCount64,__originalMethod.Name=="OnHeartbeatReceived",__state);
    }
    static string Clean(string s){
        Span<char> buffer=stackalloc char[100];int count=0;
        foreach(char c in s){
            if(char.IsControl(c)||char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format)continue;
            buffer[count++]=c;
            if(count==buffer.Length)break;
        }
        if(count>0&&char.IsHighSurrogate(buffer[count-1]))count--;
        return count==s.Length?s.Trim():new string(buffer[..count].Trim());
    }
    internal static void ReceiveChat(ulong sender, bool relay, ReadOnlyMemory<byte> payload){
        var current = traffic;
        if (hud is not null) current.Receive(sender,relay,payload);
    }
    static bool Send(string text,bool host) => ChatWire.Send(text,host);
    static readonly HashSet<Control> pages=new();
    static void UpdateHudVisibility(){
        pages.RemoveWhere(p=>!GodotObject.IsInstanceValid(p));
        var hidden=pages.Any(p=>p.IsVisibleInTree());
        if(hidden)ClearToast();
        if(GodotObject.IsInstanceValid(hud)){
            if(hud!.Visible==hidden)hud.Visible=!hidden;
            if(!hud.Visible && ChatEditing)chatEditor?.ReleaseFocus();
        }
    }
    internal static void TrackPage(Control __0)=>Guard(()=>{
        if(!pages.Add(__0))return;
        void Remove(){
            __0.VisibilityChanged-=UpdateHudVisibility;__0.TreeExiting-=Remove;
            pages.Remove(__0);UpdateHudVisibility();
        }
        __0.TreeExiting+=Remove;__0.VisibilityChanged+=UpdateHudVisibility;UpdateHudVisibility();
    });
    internal static string? FrameRoom(bool currentHud)=>
        currentHud && Active && ChatWire.Service is {IsConnected:true} ? AdmissionTransport.Session : null;
    static Action? detachHud;
    internal static void End()=>Guard(()=>{
        ClearSession();Unwatch();FrameWork.Publish(null,false,0);
        var old=hud;hud=null;traffic=new();ChatInbox=new();ChatEditing=false;chatEditor=null;chatControls=null;
        var detach=detachHud;detachHud=null;
        if(detach!=null)Guard(detach);
        if(GodotObject.IsInstanceValid(old)){old!.Visible=false;old.QueueFree();}
    });
    // Budget 412 logical pixels. Long custom phrases wrap the grid, never the HUD.
    internal static int QuickColumns(string[] words)=>Math.Clamp(words.Length,1,
        words.Any(w=>w.Length>7)?2:words.Any(w=>w.Length>3)?3:6);
    internal static void Begin()=>Guard(()=>{
        End();NewSession();var layer=hud=new CanvasLayer{Layer=8,Name="LanCrewHud"};
        var tree=(SceneTree)Engine.GetMainLoop();
        tree.Root.AddChild(layer);UpdateHudVisibility();
        var current=traffic;
        var box=new VBoxContainer{CustomMinimumSize=new Vector2(174,0),MouseFilter=Control.MouseFilterEnum.Ignore};layer.AddChild(box);
        box.AddThemeConstantOverride("separation",5);
        var tab=new Button{Text="同行 · 待采样",ToggleMode=true,TooltipText="点击展开队伍与网络详情 · 拖动可记住位置"};
        Paint(tab,"users","hud",17);Ink(tab,17,Muted);box.AddChild(tab);var reposition=Layout(box,tab);
        FrameLoad load=default;HudCaptionPaint captionPaint=new(tab.Text,"");
        bool sampleFaultReported=false,layoutQueued=false;string? sampledRoom=null;
        void Reflow(){
            layoutQueued=false;
            if(layer!=hud || !GodotObject.IsInstanceValid(box) || box.IsQueuedForDeletion() || !layer.Visible)return;
            using var work=FrameWork.Measure(FrameWork.Kind.Ui);
            box.ResetSize();FrameWork.UiWrite(layout:true);
        }
        var reflow=Callable.From(Reflow);
        void QueueLayout(){if(layoutQueued || !layer.Visible)return;layoutQueued=true;reflow.CallDeferred();}
        void SampleFrame(){
            try {
                var room=FrameRoom(layer==hud);
                var now=System.Environment.TickCount64;
                if(sampledRoom!=room){FrameWork.ResetWindow();sampledRoom=room;}
                if(room==null){load=default;FrameWork.Publish(null,false,now);return;}
                var report=load.Sample(room,now,FrameWork.TakeActivity());
                FrameWork.Publish(room,load.High,now);
                if(report is {} value){
                    var work=FrameWork.Drain();
                    if(value.Slow>0 || work.LongWork)Console.WriteLine(value.Message+" "+work.Message);
                }
            } catch(Exception ex) {
                load=default;FrameWork.Publish(null,false,0);
                if(!sampleFaultReported){sampleFaultReported=true;Console.Error.WriteLine("[LanCrew Frame] sample failed; advisory state reset: "+ex.GetType().Name);}
            }
        }
        var bubble=Bubble(layer);long expires=0;
        void FitPreview()=>FitBubble(bubble,box);
        void Silence(){
            load.InvalidateCaption();
            current.SuppressPending();if(bubble.Visible)bubble.Hide();expires=0;
        }
        layer.VisibilityChanged+=Silence;box.ItemRectChanged+=FitPreview;bubble.Resized+=FitPreview;
        var alert=new Label{Visible=false,MouseFilter=Control.MouseFilterEnum.Ignore,AutowrapMode=TextServer.AutowrapMode.WordSmart};
        Ink(alert,17,"ffdb9e");alert.AddThemeStyleboxOverride("normal",Plate("492b2b","c28958"));box.AddChild(alert);
        var panel=new PanelContainer{Visible=false};box.AddChild(panel);
        var frame=Plate("152a37fa",Brass,16,14);frame.CornerDetail=1;frame.SetCornerRadiusAll(19);frame.ShadowSize=5;frame.ShadowOffset=new Vector2(0,3);
        panel.AddThemeStyleboxOverride("panel",frame);
        var rows=new VBoxContainer{CustomMinimumSize=new Vector2(412,0)};panel.AddChild(rows);rows.AddThemeConstantOverride("separation",9);
        Caption(rows,"队伍网络",19,Gold);
        var peers=new Label{AutowrapMode=TextServer.AutowrapMode.WordSmart};Ink(peers,16,Mint);rows.AddChild(peers);
        var graphTitle=new Label{AutowrapMode=TextServer.AutowrapMode.WordSmart};Ink(graphTitle,14,Muted);rows.AddChild(graphTitle);
        var graph=new NetworkGraph{CustomMinimumSize=new Vector2(0,64),MouseFilter=Control.MouseFilterEnum.Ignore};rows.AddChild(graph);
        var toolbar=new HBoxContainer();rows.AddChild(toolbar);
        var check=Tool(toolbar,"开局检查","shield-check",()=>Notice(box,Preflight()),"go",16);
        check.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        Tool(toolbar,"换边",null,()=>{
            var left=box.GetGlobalRect().GetCenter().X<box.GetViewportRect().Size.X/2;
            var corner=options.HudX.HasValue?(left?1:0)+(options.HudY>.5f?2:0):options.Corner^1;
            StoreOptions(options with {Corner=corner,HudX=null,HudY=null});reposition();
        },"plain",16).TooltipText="左右切换同行面板，并记住位置";
        Tool(toolbar,"复位",null,()=>{
            StoreOptions(options with {Corner=1,HudX=null,HudY=null});reposition();
        },"plain",16).TooltipText="清除拖动位置，恢复右上角";
        var actions=new HBoxContainer{Visible=false};rows.AddChild(actions);
        void Add(string title,string icon,Action action,string tone="plain"){
            var b=Tool(actions,title,icon,action,tone,16);b.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        }
        Add("快速 SL","history",()=>Call("QuickReload","Request"),"go");
        Add("同种重开","rotate-ccw",()=>_=Decide(true,Restart.Same));
        Add("随机重开","shuffle",()=>_=Decide(true,Restart.Random));
        var automatic=Tool(rows,"掉线自动重建：关（仅本房）",null,()=>{
            if(layer!=hud||watched==null||dialog||disconnected||!Active||!RunManager.Instance.IsInProgress)return;
            autoRebuild=!autoRebuild;
            Report(autoRebuild?"本房已开启：10 秒后重建，队友手动加入，可取消。":"已关闭自动重建");
        },"plain",16);
        automatic.Visible=false;
        automatic.TooltipText="开启后队友意外掉线将倒计时 10 秒并自动回档重建，期间可取消。队友手动加入并确认空闲角色，换房自动关闭。";
        Caption(rows,"队伍消息",19,Gold);
        var history=new Label{Text="暂无消息",AutowrapMode=TextServer.AutowrapMode.WordSmart,MaxLinesVisible=6};
        Ink(history,17,Muted);history.AddThemeStyleboxOverride("normal",Plate("0d1b27",Seam,10,8));rows.AddChild(history);
        var compose=new HBoxContainer();rows.AddChild(compose);
        var hotkeyText=LanSession.Settings.ChatHotkey;
        var input=chatEditor=new LineEdit{MaxLength=72,PlaceholderText=string.IsNullOrWhiteSpace(hotkeyText)||hotkeyText.Trim().Equals("off",StringComparison.OrdinalIgnoreCase)?"输入队伍消息，回车发送":$"{hotkeyText.Trim()} 输入 · 回车发送",SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};
        input.FocusEntered+=()=>{if(layer==hud)ChatEditing=true;};
        input.FocusExited+=()=>{if(layer==hud)ChatEditing=false;};
        input.Theme=NativeUi.InputTheme;Ink(input,17,Cream);compose.AddChild(input);
        var words=QuickChatWords();
        var quick=new GridContainer{Columns=QuickColumns(words)};rows.AddChild(quick);
        quick.AddThemeConstantOverride("h_separation",6);quick.AddThemeConstantOverride("v_separation",6);
        var rebuild=Tool(box,"保存并重建","refresh-cw",()=>_=Decide(true),"gold");rebuild.Visible=false;
        var lines=new Queue<string>();int unread=0;long lastActivity=System.Environment.TickCount64;
        bool historyDirty=true;
        void HistoryResized()=>historyDirty=true;
        history.Resized+=HistoryResized;
        void Show(string line,bool preview=false){
            lines.Enqueue(line);while(lines.Count>5)lines.Dequeue();
            historyDirty=true; // Materialize/measure history only when it can be seen.
            bool reading=panel.Visible && layer.Visible;
            if(reading){lastActivity=System.Environment.TickCount64;return;}
            unread=HudFeedback.AfterMessage(unread,reading);
            if(!preview||!layer.Visible)return;
            bubble.Text=PreviewLine(line);bubble.Show();bubble.ResetSize();FitPreview();
            expires=System.Environment.TickCount64+4500;
        }
        void TogglePanel(bool open){
            if(layer!=hud)return;
            Silence();unread=0;
            if(panel.Visible!=open){panel.Visible=open;tab.Icon=Icon(open?"chevron-up":"users");historyDirty=true;QueueLayout();}
            if(open)lastActivity=System.Environment.TickCount64;
            if(!open && ChatEditing)input.ReleaseFocus();
        }
        bool CanFocus(){
            if(layer!=hud || dialog || ReloadCommand.Busy)return false;
            for(Node? owner=layer.GetViewport().GuiGetFocusOwner();owner!=null;owner=owner.GetParent())
                if(owner is LineEdit or TextEdit)return false;
            return HudFeedback.ShouldFocusHotkey(Active,layer.Visible,NativeUi.Top!=null,false,ChatEditing);
        }
        var controls=chatControls=new ChatControls(()=>LanSession.Settings.ChatHotkey,CanFocus,
            tab.SetPressedNoSignal,TogglePanel,()=>input.GrabFocus());
        tab.Toggled+=controls.Toggle;
        bool Ready()=>Active&&ChatWire.Service?.IsConnected==true;
        long last=-1000;
        void Submit(string raw,bool typed)=>Guard(()=>{
            if(layer!=hud||!layer.Visible)return;
            var text=Clean(raw);long now=System.Environment.TickCount64;
            if(text.Length==0)return;
            if(now-last<700){Show("发送过快，请稍候再试。");return;}
            last=now;lastActivity=now;
            if(!Ready()){Show("队伍频道尚未连接，请稍候再发。");return;}
            bool host=LanSession.LocalId==1;
            var message=host?Clean(Name(1)+"："+text):text;
            if(!Send(message,host)){Show("消息未发出，请检查连接后重试。");return;}
            if(host)Show(message);
            if(typed){input.Clear();input.ReleaseFocus();}
        });
        void Typed(string text)=>Submit(text,true);
        input.TextSubmitted+=Typed;
        var send=Tool(compose,"发送","send",()=>Typed(input.Text),"go");send.TooltipText="发送";
        foreach(var word in words){
            var b=Tool(quick,word,null,()=>Submit(word,false),"plain",16);
            b.ClipText=true;b.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
            b.TooltipText=word;b.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        }
        var wait=new PartyWait(layer);
        var timer=new Godot.Timer{WaitTime=.5,IgnoreTimeScale=true,ProcessMode=Node.ProcessModeEnum.Always};layer.AddChild(timer);
        void Tick()=>Guard(()=>{
            if(layer!=hud)return;
            using var work=FrameWork.Measure(FrameWork.Kind.Ui);
            bool playing=RunManager.Instance.IsInProgress;
            // Protection, recovery and chat retain their original timer cadence,
            // including while hidden or under frame pressure.
            Guard(()=>wait.Tick(Active && playing));
            CheckReturn();
            bool rebuildVisible=disconnected && watched!=null && !dialog && playing;
            if(layer.Visible && rebuild.Visible!=rebuildVisible){rebuild.Visible=rebuildVisible;QueueLayout();}
            if(watched!=null && playing && SaveLibrary.ActiveEntry is {} activeEntry && markedId!=activeEntry.Id)Guard(MarkSession);
            long now=System.Environment.TickCount64;
            if(HudFeedback.ShouldAutoCollapse(AutoCollapseEnabled,panel.Visible,ChatEditing,layer.Visible,now,lastActivity))controls.Toggle(false);
            if(bubble.Visible&&now>=expires)bubble.Hide();
            for(int i=0;i<8 && current.Next(out var m,out bool preview);i++){
                if(!Ready())continue;
                if(!m.Relay){Show(m.Text,preview);continue;}
                if(LanSession.LocalId!=1||!AdmissionTransport.Names.ContainsKey(m.Id.ToString())||!current.CanRelay(m.Id,now))continue;
                var line=Clean(Name(m.Id)+"："+m.Text);Show(line,preview);Send(line,true);
            }
            if(ChatWire.Service?.IsConnected==true){
                if(watched?.NetHost?.ConnectedPeerIds is {} online)current.Expect(online);
                else current.ExpectHost();
            }
            if(layer.Visible && panel.Visible)unread=0;
            if(layer.Visible && current.Caption(ref load,FrameRoom(layer==hud),now,unread) is (var caption,var ink)){
                try {
                    var changed=captionPaint.Change(caption,ink);
                    if(changed.Ink){
                        tab.BeginBulkThemeOverride();
                        try { foreach(var key in hudInkNames)tab.AddThemeColorOverride(key,new Color(ink)); }
                        finally { tab.EndBulkThemeOverride(); }
                        FrameWork.UiWrite(ink:true);
                    }
                    if(changed.Text){tab.Text=caption;FrameWork.UiWrite(text:true);QueueLayout();}
                } catch { load.InvalidateCaption();captionPaint=default;FrameWork.Failed(FrameWork.Kind.Ui);throw; } // Retry a failed paint; do not hide it.
            }
            if(panel.Visible && layer.Visible){
                var label=playing?"网络与 FRP 诊断":"开局检查 · 网络与模组";
                if(check.Text!=label){check.Text=label;FrameWork.UiWrite(text:true);}
                bool actionsVisible=watched!=null && !dialog && playing;
                if(actions.Visible!=actionsVisible){actions.Visible=actionsVisible;QueueLayout();}
                bool automaticVisible=actionsVisible&&!disconnected;
                if(automatic.Visible!=automaticVisible){automatic.Visible=automaticVisible;QueueLayout();}
                var automaticText=autoRebuild?"掉线自动重建：开（10 秒可取消）":"掉线自动重建：关（仅本房）";
                if(automatic.Text!=automaticText){automatic.Text=automaticText;FrameWork.UiWrite(text:true);}
                var graphPeer=graph.Peer;
                graph.Refresh(current,now,out graphPeer);
                var graphCaption="近 60 秒 · "+(graphPeer==0?"待采样":Clean(Name(graphPeer)))+" · "+graph.PeakText+
                    $"\n0–{graph.Ceiling} ms · 红标丢包 ≥1.5% · 缺样留空";
                if(graphTitle.Text!=graphCaption){graphTitle.Text=graphCaption;FrameWork.UiWrite(text:true);}
                var live=current.Live(now);
                var details=live.Length==0?"暂无网络采样 · 等待队友心跳":string.Join("\n",live.Select(k=>Clean(Name(k.Key))+"\n"+k.Value.Text));
                var detailsTransfer=Sts2LanCoop.Mod.QuickReload.TransferStatus;
                if(detailsTransfer.Length!=0)details+="\n"+detailsTransfer;
                if(peers.Text!=details){peers.Text=details;FrameWork.UiWrite(text:true);}
                if(historyDirty){
                    historyDirty=false;
                    var text=lines.Count==0?"暂无消息":string.Join("\n",lines);
                    if(history.Text!=text){history.Text=text;FrameWork.UiWrite(text:true);}
                    var skipped=Math.Max(0,history.GetLineCount()-6);
                    if(history.LinesSkipped!=skipped)history.LinesSkipped=skipped;
                }
            }
            var warning=Active&&!RunStateTrust.Trusted?RunStateTrust.Warning:now<until?status:"";
            if(layer.Visible && alert.Text!=warning){
                alert.Text=warning;FrameWork.UiWrite(text:true);
                if(alert.Visible!=(warning.Length>0))alert.Visible=warning.Length>0;
                QueueLayout();
            }

        });
        bool detached=false;
        void Detach(){
            if(detached)return;detached=true;
            load=default;
            if(hud==layer || hud==null)FrameWork.Publish(null,false,0);
            if(GodotObject.IsInstanceValid(tree))tree.ProcessFrame-=SampleFrame;
            if(GodotObject.IsInstanceValid(layer)){layer.TreeExiting-=Detach;layer.VisibilityChanged-=Silence;}
            if(GodotObject.IsInstanceValid(box))box.ItemRectChanged-=FitPreview;
            if(GodotObject.IsInstanceValid(bubble))bubble.Resized-=FitPreview;
            if(GodotObject.IsInstanceValid(timer)){timer.Stop();timer.Timeout-=Tick;}
            Guard(wait.Detach);
            if(GodotObject.IsInstanceValid(tab))tab.Toggled-=controls.Toggle;
            if(GodotObject.IsInstanceValid(input))input.TextSubmitted-=Typed;
            if(GodotObject.IsInstanceValid(history))history.Resized-=HistoryResized;
            if(hud==layer){hud=null;detachHud=null;ChatEditing=false;chatEditor=null;chatControls=null;}
        }
        detachHud=Detach;layer.TreeExiting+=Detach;timer.Timeout+=Tick;timer.Start();
        tree.ProcessFrame+=SampleFrame;
    });
}
