using Godot;
using Stopwatch=System.Diagnostics.Stopwatch;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Native Godot controls/signals; session and transport work is delegated to LanSession.
internal enum LanPage { Create, Join, Settings }

internal sealed class LanPanel
{
    private readonly NMultiplayerSubmenu _menu;
    private readonly NativePage _layer;
    private VBoxContainer _target = null!;
    private readonly VBoxContainer _body;
    private readonly Label _status;
    private readonly LineEdit _name;
    private readonly LineEdit _port = null!;
    private readonly LineEdit _external = null!;
    private readonly LanPage _page;
    private readonly LineEdit _address = null!;
    private readonly LineEdit _runName = null!;
    private readonly LineEdit _reloadKey = null!;
    private readonly LineEdit _sameKey = null!, _randomKey = null!, _chatKey = null!;
    private readonly LineEdit _quickChat = null!;
    internal LineEdit _quickChatInput=>_quickChat;
    internal LineEdit? _hudScale;
    internal LineEdit? _panelScale;
    internal CheckButton? _autoCollapse;
    internal VBoxContainer? _optionsHost;
    private readonly CheckButton _shareMods = null!;
    private readonly VBoxContainer _slots = null!;
    private AdmissionMessage? _inspected;
    private Endpoint? _inspectedEndpoint;
    private CancellationTokenSource? _requestCancel;
    private readonly UiAction _host = null!;
    private readonly UiAction _join = null!;
    private readonly UiAction _sync = null!;
    private readonly UiAction _restore = null!;
    private readonly UiAction? _organizeWorkshop;
    private readonly UiAction? _restoreWorkshop;
    private readonly UiAction _unlock = null!;
    private readonly UiAction _close;
    private readonly string? _hostBlock;
    private readonly string? _joinBlock;
    private CancellationTokenSource? _joinCancellation;
    private bool _busy;
    private bool _disposed;
    private bool _allowPending=true;
    private ReturnAddress? _returning;

    public static void Open(NMultiplayerSubmenu menu, LanPage page = LanPage.Create, ReturnAddress? returning=null)
    {
        if (menu.HasNode("LanCoopPanel") || NativeUi.Top!=null) return;
        try {
            var panel=new LanPanel(menu,page,returning);
            if(returning!=null && page==LanPage.Join)_=panel.Join(); // Only called by the explicit return button.
        }
        catch (Exception ex)
        {
            UiError.Log("无法打开面板",ex);
            menu.GetNodeOrNull<NativePage>("LanCoopPanel")?.QueueFree();
            NativeUi.Notice(menu,"联机面板无法打开",UiError.ForUser(ex,"联机面板无法打开：请返回后重试；详情已写入日志。"));
        }
    }

    // Explicit home quick-join entry: only after a friend button click, never on page open.
    public static void OpenRecent(NMultiplayerSubmenu menu,string address)
    {
        if(menu.HasNode("LanCoopPanel") || NativeUi.Top!=null)return;
        try
        {
            var panel=new LanPanel(menu,LanPage.Join,null);
            panel.UseRecent(address,LanSession.Settings.RecentFriends.GetValueOrDefault(address));
        }
        catch(Exception ex)
        {
            UiError.Log("无法打开快捷加入",ex);
            menu.GetNodeOrNull<NativePage>("LanCoopPanel")?.QueueFree();
            NativeUi.Notice(menu,"无法打开快捷加入",UiError.ForUser(ex,"无法打开快捷加入：请从加入页手动输入地址；详情已写入日志。"));
        }
    }

    private LanPanel(NMultiplayerSubmenu menu, LanPage page, ReturnAddress? returning)
    {
        var started=Stopwatch.GetTimestamp();
        var settings=LanSession.Settings;
        _menu=menu;_page=page;_returning=returning;
        _hostBlock=page==LanPage.Create?LanSession.GetHostBlockReason():null;
        _joinBlock=page==LanPage.Join?LanSession.GetJoinBlockReason():null;
        var gates=Stopwatch.GetTimestamp();
        _layer=new NativePage { Name="LanCoopPanel",Form=true,CanCancelBusy=true,Heading=page switch
        { LanPage.Create=>"创建房间",LanPage.Join=>"加入房间",_=>"联机设置" } };
        try
        {
            _layer.Prepare();_body=_layer.Body;_target=_body;_status=_layer.Status;
            _status.Visible=true;_layer.CloseRequested=CloseOrCancel;
            if(page==LanPage.Settings)Section("身份与网络");
            _name=Input("昵称 · 最多 24 个字符",settings.PlayerName);_name.MaxLength=24;
            if(page!=LanPage.Join)
            {
                _port=Input("本机 UDP 监听端口",settings.HostPort.ToString());_port.MaxLength=5;
                _external=Input("公网邀请地址 · 使用 FRP 时填写，局域网留空",settings.ExternalEndpoint);
                _external.MaxLength=260;_external.PlaceholderText="节点域名:外部 UDP 端口";
                void PortHint(string text) => _status.Text=ushort.TryParse(text,out var port)&&port!=0
                    ?$"使用 FRP 时，请将外部 UDP 端口转发到本机 {port}。":"端口范围为 1 至 65535。";
                _port.TextChanged+=PortHint;PortHint(_port.Text);
            }
            // Construct exactly one page; absent fields must never be validated or saved.
            if(page==LanPage.Create)
            {
                _runName=Input("对局名称",$"多人冒险 {DateTime.Now:MM-dd HH:mm}");_runName.MaxLength=40;
                _shareMods=new CheckButton { Text="允许分享本房间所需模组",ButtonPressed=settings.ShareMods };
                LanCrew.Plugin.Paint(_shareMods,size:22);_target.AddChild(_shareMods);
                if(!LanCapability.Windows)
                {
                    _shareMods.ButtonPressed=false;_shareMods.Disabled=true;
                    Text(LanCapability.Linux?"Linux 支持模组检查，请队友手动安装相同模组。":"手机房主（试验功能）：不分发模组，朋友需自行装好相同模组。开房、对局和快速SL时请让游戏保持在前台。",20);
                }
                Text("最多 4 人（含房主）。建房后在大厅选角、邀请好友。",22);
                _host=new UiAction(_layer.Footer,"创建房间",()=>_=Host());_host.Disabled=_hostBlock!=null;
                if(_hostBlock!=null)Text(_hostBlock,20);
            }
            else if(page==LanPage.Join)
            {
                _address=Input("房主 IP / 域名:端口",returning?.Seat.Endpoint.ToString()??settings.RecentConnections.FirstOrDefault()??"");
                _address.PlaceholderText="房主地址:端口，也可粘贴完整邀请";_address.MaxLength=260;_address.Secret=true;
                var tools=new HBoxContainer();tools.AddThemeConstantOverride("separation",12);_target.AddChild(tools);
                new UiAction(tools,"显示 / 隐藏地址",()=>{if(!_busy)_address.Secret=!_address.Secret;});
                new UiAction(tools,"粘贴邀请",()=>{
                    if(_busy)return;
                    if(RoomInvite.Parse(DisplayServer.ClipboardGet()) is not {} address)
                    {_status.Text="剪贴板中没有有效的房间地址。";return;}
                    _returning=null;ResetInspection();_address.Text=address.ToString();_status.Text="已填入地址，尚未连接。";
                });
                new UiAction(tools,"查看房间",()=>_=Inspect());
                _sync=new UiAction(tools,LanCapability.Android?"下载主机模组":LanCapability.Linux?"检查模组":"检查 / 同步模组",()=>_=SyncMods());
                _sync.Disabled=!LanCapability.CanInspectMods;
                _slots=new VBoxContainer();_target.AddChild(_slots);
                _join=new UiAction(_layer.Footer,"连接房间",()=>_=Join());_join.Disabled=_joinBlock!=null;
                if(_joinBlock!=null)Text(_joinBlock,20);
                _address.TextSubmitted+=text=>{if(!_busy&&_joinBlock==null)_=Join();};
                _address.TextChanged+=_=>{if(!_busy){_returning=null;ResetInspection();}};
                if(settings.RecentConnections.Count>0)Recent(settings);
                if(LanCapability.Android)Text("下载后须退出游戏，通过启动器手动导入兼容包并重启。",20);
                Text("玩法模组及依赖须一致，美化模组可不同。",20);
                _status.Text="可先查看房间和模组，再连接。续局时会显示可接管角色。";
            }
            else
            {
                Section("快捷键与聊天");
                _reloadKey=Input("快速 SL 快捷键 · 例如 Ctrl+F8，填 off 关闭",settings.QuickReloadHotkey);
                _sameKey=Input("同种重开 · 单人或房主，默认 off（如 Shift+F9）",settings.SameRestartHotkey);
                _randomKey=Input("随机重开 · 单人或房主，默认 off（如 Shift+F10）",settings.RandomRestartHotkey);
                _chatKey=Input("聊天输入快捷键 · 默认 F6，填 off 关闭",settings.ChatHotkey);
                _quickChat=Input("自定义快捷语 · 1–6 条，用 | 分隔，每条最多 12 字",string.Join("|",LanCrew.Plugin.QuickChatWords()));
                _optionsHost=new VBoxContainer();_target.AddChild(_optionsHost);_optionsHost.AddThemeConstantOverride("separation",8);
                Section("模组与维护");
                if(LanCapability.Windows)
                {
                    _restore=Button("恢复同步前的模组配置",()=>_=RestoreMods());_restore.Disabled=LanCapability.ModSyncBlockReason!=null;
                    _organizeWorkshop=Button("整理 Steam 工坊原目录",()=>_=OrganizeWorkshop());
                    _restoreWorkshop=Button("恢复工坊目录整理",()=>_=OrganizeWorkshop(true));
                    _unlock=Button("共用原版 / 模组解锁",()=>{if(!_busy)SharedUnlocks.Configure(_menu,text=>{if(!_disposed)_status.Text=text;});});
                    _unlock.Disabled=LanCapability.SharedUnlockBlockReason!=null;
                }
                new UiAction(_layer.Footer,"保存设置",()=>{if(_busy||_disposed)return;try{ApplySettings();_status.Text="";LanCrew.Plugin.Toast(_layer,"设置已保存，下次建房时使用。");}catch(Exception ex){_status.Text=UiError.ForUser(ex,"设置未保存：请检查填写内容与配置目录权限后重试；详情已写入日志。");}});
            }
            _close=new UiAction(_layer.Footer,"返回",CloseOrCancel);_layer.Footer.MoveChild(_close.Node,0);
            _layer.TreeExiting+=Dispose;
            var controls=Stopwatch.GetTimestamp();
            if(page==LanPage.Settings)LanCrew.Plugin.Configure(this);
            var extras=Stopwatch.GetTimestamp();
            menu.AddChild(_layer);
            var attached=Stopwatch.GetTimestamp();
            NativeUi.FocusPage(_layer,page==LanPage.Join?_address:_name);
            var focused=Stopwatch.GetTimestamp();
            void Status(string text){if(!_disposed)_status.Text=text;}
            try
            {
                if(page==LanPage.Join && returning==null)
                {
                    var expected=_address.Text;
                    // Matching text alone cannot distinguish an untouched default from a
                    // deliberate choice of the same friend, or an edit back to that address.
                    bool Current()=>_allowPending&&!_disposed&&!_busy&&!_layer.IsQueuedForDeletion()&&_address.Text==expected;
                    ModSyncWorkflow.ShowPending(_menu,value=>{
                        if(!Current())return;
                        _address.Text=value;expected=value;
                        _allowPending=true; // Our own TextChanged may have reset inspection; allow the paired status.
                    },text=>{if(Current())Status(text);});
                }
                if(page==LanPage.Settings&&LanCapability.Windows)WorkshopOrganizationWorkflow.ShowLastResult(Status);
            }
            catch(Exception ex){if(LanCrew.Plugin.PanelError(ex,Status)!=null)throw;}
            var finished=Stopwatch.GetTimestamp();
            GD.Print($"[LanCrew] {page} panel: checks={Stopwatch.GetElapsedTime(started,gates).TotalMilliseconds:F2} ms, detached controls={Stopwatch.GetElapsedTime(gates,controls).TotalMilliseconds:F2} ms, extras={Stopwatch.GetElapsedTime(controls,extras).TotalMilliseconds:F2} ms, attach={Stopwatch.GetElapsedTime(extras,attached).TotalMilliseconds:F2} ms, focus={Stopwatch.GetElapsedTime(attached,focused).TotalMilliseconds:F2} ms, pending={Stopwatch.GetElapsedTime(focused,finished).TotalMilliseconds:F2} ms, total={Stopwatch.GetElapsedTime(started,finished).TotalMilliseconds:F2} ms, controls={NativeUi.Walk(_layer).OfType<Control>().Count()}");
        }
        catch { Dispose();throw; }
    }

    private void Dispose()
    {
        if(_disposed)return;
        _disposed=true;
        // Only the lobby is reusable. Retire this page before running any cancel callbacks.
        if(!_layer.IsQueuedForDeletion())_layer.QueueFree();
        _inspected=null;_inspectedEndpoint=null;
        LanCrew.Plugin.ForgetInspection(this);
        _joinCancellation?.Cancel();_requestCancel?.Cancel();
    }

    internal bool ShowsInspection(Endpoint endpoint,string session) => !_disposed &&
        !_layer.IsQueuedForDeletion() && _inspectedEndpoint==endpoint && _inspected?.Session==session;

    private void Recent(LanSettings settings)
    {
        Text("最近连接仅存本机。昵称不能证明身份，同步前请核实房主。",21);
        int index=0;
        foreach(var recent in settings.RecentConnections)
        {
            var friend=settings.RecentFriends.GetValueOrDefault(recent);
            index++;
            var title=friend==null ? $"最近连接 {index} · 填入地址" :
                $"{index} · {friend.HostName}   {friend.Joined.ToLocalTime():MM-dd HH:mm} · 检查并加入";
            Button(title,()=>UseRecent(recent,friend));
        }
        Button("清空最近好友和连接",async ()=>{
            if(_busy||!await NativeUi.Confirm(_menu,"清空最近好友和连接？","仅移除本机连接历史，不影响身份与存档。","清空")||_disposed||_busy)return;
            var addresses=settings.RecentConnections;var names=settings.RecentFriends;
            settings.RecentConnections=[];settings.RecentFriends=[];
            try {LanSession.Save();}
            catch(Exception){settings.RecentConnections=addresses;settings.RecentFriends=names;_status.Text="未能清空，请检查配置目录权限。";return;}
            _layer.QueueFree();
        });
    }

    private void UseRecent(string address,RecentFriend? friend)
    {
        if(_busy||_disposed)return;
        _returning=null;_address.Secret=true;
        _address.Text=address;
        ResetInspection();
        if(friend!=null && _joinBlock==null)_=Join();
        else _status.Text=_joinBlock??"已填入历史地址，尚未连接。";
    }

    private Label Text(string text, int size = 24) => NativeUi.Label(_target, text, size);
    private void Section(string title){var label=NativeUi.Label(_target,title,27,true);label.Name="Section_"+title;}
    private LineEdit Input(string label, string value)
    {
        var field=new VBoxContainer();field.AddThemeConstantOverride("separation",4);_target.AddChild(field);
        NativeUi.Label(field,label,22);
        return NativeUi.Input(field,value);
    }

    private UiAction Button(string text, Action action) => new(_target, text, action);

    private void ResetInspection()
    {
        _allowPending=false;
        _inspected = null; _inspectedEndpoint = null; _status.Text = "";
        LanCrew.Plugin.ForgetInspection(this);
        if(_slots!=null)foreach (var child in _slots.GetChildren()) { _slots.RemoveChild(child); child.QueueFree(); }
    }
    private void ApplySettings()
    {
        ushort port=0;
        if (_page!=LanPage.Join && (!ushort.TryParse(_port.Text.Trim(), out port) || port == 0))
            throw new InvalidDataException("监听端口应为 1–65535 的整数。");
        var name = _name.Text.Trim();
        if (name.Length is 0 or > 24 || name.Any(char.IsControl))
            throw new InvalidDataException("昵称应为 1–24 个字符，不能包含控制字符。");
        var external=_page==LanPage.Join?"":_external.Text.Trim();
        if(_page!=LanPage.Join && external.Length!=0){
            if(!external.Contains(':')||!Endpoint.TryParse(external,out var endpoint,out _))throw new InvalidDataException("请填写公网节点域名与外部端口，或留空。");
            external=endpoint!.ToString();
        }
        if(_page==LanPage.Settings){
            ReloadShortcut.ValidateSet(_reloadKey.Text,_sameKey.Text,_randomKey.Text,_chatKey.Text);
            LanCrew.Plugin.ValidateOptions(this);
        }
        LanSession.Settings.PlayerName = name;
        if(_page!=LanPage.Join){LanSession.Settings.ExternalEndpoint=external;LanSession.Settings.HostPort=port;}
        // 手机上该开关固定关闭，不覆盖玩家原有设置。
        if (LanCapability.Windows && _page==LanPage.Create) LanSession.Settings.ShareMods = _shareMods.ButtonPressed;
        if(_page==LanPage.Settings){
            LanSession.Settings.QuickReloadHotkey=_reloadKey.Text.Trim();
            LanSession.Settings.SameRestartHotkey=_sameKey.Text.Trim();
            LanSession.Settings.RandomRestartHotkey=_randomKey.Text.Trim();
            LanSession.Settings.ChatHotkey=_chatKey.Text.Trim();
        }
        LanSession.Save();
        if(_page==LanPage.Settings)LanCrew.Plugin.SaveOptions(this);
    }

    private async Task Host()
    {
        if (_busy||_disposed||_page!=LanPage.Create||_hostBlock!=null) return;
        try
        {
            SetBusy(true);
            _requestCancel=new();
            ApplySettings();
            await LanSession.Open(_menu, _runName.Text, resume:null, stop:_requestCancel.Token);
            if (!_disposed) _layer.QueueFree();
        }
        catch (OperationCanceledException ex) { if (!_disposed) _status.Text = _requestCancel?.IsCancellationRequested==true ? "已取消建房。" : UiError.ForUser(ex,"建房已取消：请检查端口与存档后重试。"); }
        catch (Exception ex)
        {
            if (!_disposed) _status.Text = UiError.ForUser(ex,"建房未完成：请检查 UDP 端口、存档与模组后重试；详情已写入日志。",detail=>UiError.Log("建房失败",detail));
            else UiError.Log("建房失败",ex);
            GD.PushWarning($"[STS2 LAN Co-op] {ex.Message}");
        }
        finally { _requestCancel?.Dispose();_requestCancel=null;if (!_disposed) SetBusy(false); }
    }

    private void Progress(string text)
    {
        if(_disposed)return;
        _status.Text=text;
        if(text.StartsWith("当前组合仅支持检查，",StringComparison.Ordinal))NativeUi.Notice(_menu,"联机检查详情",text);
    }

    private void ExplainError(string text)
    {
        if(_disposed)return;
        _status.Text=text;
        if(text.Length>84||text.Contains('\n'))NativeUi.Notice(_menu,"联机检查详情",text);
    }

    private async Task Join()
    {
        if (_busy||_disposed||_page!=LanPage.Join||_joinBlock!=null) return;
        try
        {
            ApplySettings();
            if (!Endpoint.TryParse(_address.Text, out var endpoint, out var error))
            { _status!.Text = error; return; }
            SetBusy(true);
            _requestCancel = new();
            var returning=_returning;
            var person=LanSession.Settings.PlayerId;var scope=RunStorage.Scope;
            void RequirePage(){
                if(_disposed || _layer.IsQueuedForDeletion() || !_layer.IsVisibleInTree() || !ReferenceEquals(NativeUi.Top,_layer) ||
                    person!=LanSession.Settings.PlayerId || scope!=RunStorage.Scope)throw new OperationCanceledException("入房页面、身份或配置档已变化。");
            }
            RequirePage();
            string? expectedRoom=null, hostEnvironment=null;
            if(returning!=null){
                // Do not offer mod changes for some other room now using the same endpoint.
                var target=await AdmissionTransport.Request(_menu.GetTree(),endpoint!,new(),_requestCancel.Token);
                _requestCancel.Token.ThrowIfCancellationRequested();if(_disposed)return;
                RequirePage();returning.RequireTarget(endpoint!,target,person,scope);expectedRoom=target.Session;
            }
            void Checked(SyncProfile profile){
                RequirePage();
                if(expectedRoom!=null && profile.Session!=expectedRoom)throw new IOException("检查期间房间已更换，请重新查看。");
                expectedRoom=profile.Session;hostEnvironment=ModSyncInventory.EnvironmentHash(profile.Mods);
            }
            // Platform-specific file checks precede the unchanged native admission.
            if ((LanCapability.Windows || LanCapability.Linux) &&
                !await ModSyncWorkflow.Check(_menu, endpoint!, Progress, _requestCancel.Token, Checked)) return;
            if (LanCapability.Android &&
                !await MobileModSync.Check(_menu, endpoint!, Progress, _requestCancel.Token, offerDownload: false, Checked)) return;
            _requestCancel.Token.ThrowIfCancellationRequested();if(_disposed)return;
            if(expectedRoom==null || hostEnvironment==null)throw new IOException("未完成房间与模组检查。");
            var checkedProfile=new JoinProfile(expectedRoom,hostEnvironment,ModSyncInventory.LastEnvironment);
            _status!.Text = "正在连接并检查兼容性……";
            // A preview is presentation only, never a cached admission snapshot.
            _inspected = await AdmissionTransport.Request(_menu.GetTree(), endpoint!, new(), _requestCancel.Token);
            _requestCancel.Token.ThrowIfCancellationRequested();if(_disposed)return;
            _inspectedEndpoint = endpoint;
            RequirePage();
            checkedProfile.Require(_inspected,ModSyncInventory.LastEnvironment);
            returning?.RequireTarget(endpoint!,_inspected,person,scope);
            if(_inspected.Running){_status.Text=CrewLayout.RoomStatus(_inspected);_inspected=null;return;}
            ulong? selectedSlot = null;
            if (_inspected.Resume)
            {
                _status.Text = "请选择要接管的存档角色。";
                var choice = await SavedRolePicker.Choose(_menu, endpoint!, _inspected, _requestCancel.Token);
                _requestCancel.Token.ThrowIfCancellationRequested();if(_disposed)return;
                if (choice == null) { _status.Text = "已返回房间，尚未认领角色。"; return; }
                _inspected = choice.Room; selectedSlot = choice.Slot;
            }
            RequirePage();
            await LanSession.Join(_menu, endpoint!, cancellation => _joinCancellation = cancellation, selectedSlot, _inspected, checkedProfile);
            _joinCancellation = null;
            if (!_disposed) _layer.QueueFree();
        }
        catch (OperationCanceledException ex) { if (!_disposed) _status!.Text = ex.Message.StartsWith("已取消") ? ex.Message : "连接已取消或超时，请检查地址、组网和 UDP 隧道。"; }
        catch (ClientConnectionFailedException ex)
        {
            NetworkDiagnosis.ReportJoinFailure(ex.info,text=>{if(!_disposed)_status!.Text=text;});
        }
        catch (AdmissionRequestException ex)
        {
            NetworkDiagnosis.ReportAdmissionFailure(ex,ExplainError);
        }
        catch (Exception ex)
        {
            ExplainError(UiError.ForUser(ex,"加入未完成：请核对地址、网络与版本后重试；详情已写入日志。",detail=>UiError.Log("加入失败",detail)));
            GD.PushWarning($"[STS2 LAN Co-op] {ex}");
        }
        finally
        {
            _joinCancellation = null;
            _requestCancel?.Dispose(); _requestCancel=null;
            _inspected=null;_inspectedEndpoint=null;
            LanCrew.Plugin.ForgetInspection(this);
            if (!_disposed) SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        if(_disposed||_busy==busy)return;
        if(busy)_allowPending=false;
        _busy = busy; _layer.Busy = busy;
        if(_host!=null)_host.Disabled = busy || _hostBlock != null;
        if(_join!=null)_join.Disabled = busy || _joinBlock != null;
        if(_sync!=null)_sync.Disabled = busy || !LanCapability.CanInspectMods;
        if(_restore!=null)_restore.Disabled = busy || LanCapability.ModSyncBlockReason != null;
        if (_organizeWorkshop != null) _organizeWorkshop.Disabled = busy;
        if (_restoreWorkshop != null) _restoreWorkshop.Disabled = busy;
        if(_unlock!=null)_unlock.Disabled = busy || LanCapability.SharedUnlockBlockReason != null;
        foreach(var input in new[]{_name,_port,_address,_runName,_reloadKey,_external,_chatKey,_quickChat,_hudScale,_panelScale})if(input!=null)input.Editable=!busy;
        if(_shareMods!=null)_shareMods.Disabled = busy || _hostBlock != null || !LanCapability.Windows;
        if(_autoCollapse!=null)_autoCollapse.Disabled = busy;
        _close.Text = busy ? "取消操作" : "返回";
        NativeUi.FocusLoop(_layer);
    }

    private void CloseOrCancel()
    {
        if(_disposed)return;
        if (_busy) { _joinCancellation?.Cancel(); _requestCancel?.Cancel(); }
        else Dispose();
    }

    private async Task SyncMods()
    {
        if(_busy||_disposed||_page!=LanPage.Join)return;
        try
        {
            if(!Endpoint.TryParse(_address.Text,out var endpoint,out var error))throw new InvalidDataException(error);
            SetBusy(true);_requestCancel=new();
            if (LanCapability.Android)
                await MobileModSync.Check(_menu,endpoint!,Progress,_requestCancel.Token, offerDownload: true);
            else await ModSyncWorkflow.Check(_menu,endpoint!,Progress,_requestCancel.Token);
        }
        catch(OperationCanceledException){if(!_disposed)_status.Text="同步已取消，下载缓存保留。";}
        catch(Exception ex){ExplainError(UiError.ForUser(ex,"模组检查未完成：请核对地址与双方版本后重试；详情已写入日志。",detail=>UiError.Log("模组检查失败",detail)));GD.PushWarning(ex.ToString());}
        finally{_requestCancel?.Dispose();_requestCancel=null;if(!_disposed)SetBusy(false);}
    }
    private async Task RestoreMods()
    {
        if(_busy||_disposed||_page!=LanPage.Settings)return;
        try{SetBusy(true);_requestCancel=new();await ModSyncWorkflow.RestoreLatest(_menu,_requestCancel.Token);}
        catch(Exception ex){if(!_disposed)_status.Text=UiError.ForUser(ex,"模组配置未恢复：请检查备份与目录权限后重试；详情已写入日志。",detail=>UiError.Log("恢复模组失败",detail));}
        finally{_requestCancel?.Dispose();_requestCancel=null;if(!_disposed)SetBusy(false);}
    }
    private async Task OrganizeWorkshop(bool restore = false)
    {
        if (_busy||_disposed||_page!=LanPage.Settings) return;
        try
        {
            SetBusy(true); _requestCancel = new();
            await WorkshopOrganizationWorkflow.Organize(_menu, text => { if (!_disposed) _status!.Text = text; }, _requestCancel.Token, restore);
        }
        catch (OperationCanceledException) { if (!_disposed) _status!.Text = "工坊整理已取消，目录未改动。"; }
        catch (Exception ex) { if (!_disposed) _status!.Text = UiError.ForUser(ex,"工坊整理未完成：请在设置中重试；详情已写入日志。",detail=>UiError.Log("工坊整理失败",detail)); GD.PushWarning(ex.ToString()); }
        finally { _requestCancel?.Dispose(); _requestCancel = null; if (!_disposed) SetBusy(false); }
    }

    private async Task Inspect()
    {
        if (_busy||_disposed||_page!=LanPage.Join) return;
        try
        {
            if (!Endpoint.TryParse(_address.Text, out var endpoint, out var error)) throw new InvalidDataException(error);
            SetBusy(true); _requestCancel = new(); _status!.Text = "正在获取房间和角色资料……";
            var info = await AdmissionTransport.Request(_menu.GetTree(), endpoint!, new(), _requestCancel.Token);
            _requestCancel.Token.ThrowIfCancellationRequested();if (_disposed) return;
            _inspectedEndpoint = endpoint; _inspected = info; ShowSlots(info);
            _status.Text=CrewLayout.RoomStatus(info);
            _layer.Scroll.CallDeferred(ScrollContainer.MethodName.EnsureControlVisible,_slots);
        }
        catch (Exception ex) { ExplainError(UiError.ForUser(ex,"查看房间未完成：请核对地址和网络后重试；详情已写入日志。",detail=>UiError.Log("查看房间失败",detail))); }
        finally { _requestCancel?.Dispose(); _requestCancel = null; if (!_disposed) SetBusy(false); }
    }

    private void ShowSlots(AdmissionMessage info)
    {
        foreach (var child in _slots.GetChildren()) { _slots.RemoveChild(child); child.QueueFree(); }
        NativeUi.Label(_slots, info.Resume ? $"{info.Name} · {info.Count}人存档" : "新的多人冒险", 28, true);
        NativeUi.Label(_slots, info.Running ? "对局正在进行。" : info.Resume ? "连接时选择已有角色，保留原来的完整进度。" : "连接后进入原版选角大厅。");
        LanCrew.Plugin.Inspect(this,info);
    }
}
