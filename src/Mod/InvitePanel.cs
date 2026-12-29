using Godot;
using MegaCrit.Sts2.Core.Multiplayer;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

internal static class InvitePanel
{
    // Test seam for local adapters only; production still uses the OS/engine lookup below.
    internal static Func<IReadOnlyList<LocalAddress>>? AddressSource;
    public static void Show(Node root, NetHostGameService host, LanSettings settings)
    {
        if(root.HasNode("LanCoopInvite"))return;
        var entry=new UiAction(root,"邀请队友",()=>{if(ReferenceEquals(LanSession.HostedService,host))Open(root,host,settings);},"LanCoopInvite");
        string autoInvite="";
        try { autoInvite=InviteDraftBuilder.Build(Addresses(),settings.HostPort,settings.ExternalEndpoint,GameBuild.Version).DefaultInvite; }
        catch(Exception ex){UiError.Log("生成邀请失败",ex);}
        var auto=new UiAction(root,"复制局域网邀请",()=>{
            if(ReferenceEquals(LanSession.HostedService,host)) CopyAuto(root,settings);
        },"LanInviteAuto","send","plain",21);
        auto.Node.TooltipText=autoInvite.Length>0?"邀请已生成：点击复制局域网邀请，不写入剪贴板直到点击。":"未读到可分享的本机地址，请在邀请页手动选择网络；不会自动暴露公网地址。";
        void Remove(MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo error){
            if(GodotObject.IsInstanceValid(entry.Node))entry.Node.QueueFree();
            if(GodotObject.IsInstanceValid(auto.Node))auto.Node.QueueFree();
            if(GodotObject.IsInstanceValid(root))root.GetNodeOrNull<Control>("LanInviteDetails")?.QueueFree();
        }
        host.Disconnected+=Remove;entry.Node.TreeExiting+=()=>host.Disconnected-=Remove;
        entry.Node.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopRight);
        entry.Node.OffsetLeft = -266; entry.Node.OffsetRight = -28; entry.Node.OffsetTop = 36; entry.Node.OffsetBottom = 98;
        auto.Node.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopRight);
        auto.Node.OffsetLeft = -266; auto.Node.OffsetRight = -28; auto.Node.OffsetTop = 106; auto.Node.OffsetBottom = 166;
    }
    private static void CopyAuto(Node root,LanSettings settings)
    {
        string invite="";
        try { invite=InviteDraftBuilder.Build(Addresses(),settings.HostPort,settings.ExternalEndpoint,GameBuild.Version).DefaultInvite; }
        catch(Exception ex){UiError.Log("生成局域网邀请失败",ex);}
        if(invite.Length==0){LanCrew.Plugin.Toast(root,"未读到可分享的本机地址；请打开邀请页手动选择网络，公网地址不会自动泄露。");return;}
        DisplayServer.ClipboardSet(invite);
        LanCrew.Plugin.Toast(root,"已复制局域网邀请，包含地址和版本。");
    }
    // 手机上 .NET 网卡接口可能读不到地址，退回引擎接口。
    private static IReadOnlyList<LocalAddress> Addresses()
    {
        if(AddressSource!=null)return AddressSource();
        try { var found = LocalAddresses.Enumerate(); if (found.Count > 0 || !LanCapability.Android) return found; }
        catch (Exception ex) when (LanCapability.Android) { UiError.Log("系统网卡读取失败，改用引擎接口",ex); }
        return LocalAddresses.Usable(IP.GetLocalInterfaces().SelectMany(item =>
            item["addresses"].AsStringArray().Select(address => (item["name"].AsString(), address))));
    }
    private static void Open(Node root, NetHostGameService host, LanSettings settings)
    {
        if (root.HasNode("LanInviteDetails")) return;
        var page = new NativePage { Name = "LanInviteDetails", Heading = "邀请朋友" };
        root.AddChild(page); page.CloseRequested = page.QueueFree;
        NativeUi.Label(page.Body, $"房主监听 UDP {settings.HostPort}", 28, true);
        NativeUi.Label(page.Body,HostDiagnostics.Tunnel(),22);
        var mode = new OptionButton { CustomMinimumSize = new Vector2(0, 54) };
        mode.AddItem(LanCapability.Android ? "局域网 / 热点" : "局域网"); mode.AddItem(LanCapability.Android ? "虚拟组网" : "Radmin VPN"); mode.AddItem("公网直连 · FRP / UDP"); page.Body.AddChild(mode);
        var addresses = new OptionButton { CustomMinimumSize = new Vector2(0, 54),FitToLongestItem=false,ClipText=true }; page.Body.AddChild(addresses);
        LanCrew.Plugin.Paint(mode,null,"plain",22);LanCrew.Plugin.Paint(addresses,null,"plain",22);
        var external = NativeUi.Input(page.Body,""); external.PlaceholderText = "节点域名:外部端口";
        var status=page.Status;status.Visible=true;
        external.MaxLength = 260;
        // Never preselect or display the public endpoint automatically.
        mode.Select(0);
        IReadOnlyList<LocalAddress> available = [];
        var copy = new UiAction(page.Body, "复制完整邀请", () =>
        {
            if(mode.Selected!=2){
                if(addresses.Selected<0 || addresses.Selected>=available.Count){status.Text="请先选择可访问的网卡。";return;}
                if(!Endpoint.TryParse(available[addresses.Selected].Endpoint(settings.HostPort),out var local,out var error)){status.Text=error;return;}
                DisplayServer.ClipboardSet(RoomInvite.Format(local!,GameBuild.Version));status.Text="";LanCrew.Plugin.Toast(page,"已复制局域网邀请，包含地址和版本。");return;
            }
            if (!external.Text.Contains(':') || !Endpoint.TryParse(external.Text,out var endpoint,out _))
            { status.Text="请填写公网地址和外部端口。"; return; }
            settings.ExternalEndpoint = endpoint!.ToString();
            try { LanSession.Save(); } catch (Exception ex) { status.Text = UiError.ForUser(ex,"邀请地址未保存：请检查配置目录写入权限后重试；详情已写入日志。",detail=>UiError.Log("邀请地址保存失败",detail)); return; }
            DisplayServer.ClipboardSet(RoomInvite.Format(endpoint,GameBuild.Version));
            status.Text="";LanCrew.Plugin.Toast(page,"已复制公网邀请，包含地址和版本。");
        }, "RoomTools");
        void Refresh()
        {
            copy.Text=mode.Selected==2?"复制公网邀请":"复制完整邀请";
            if(mode.Selected==2 && external.Text.Length==0 && settings.ExternalEndpoint.Contains(':') && RoomInvite.Parse(settings.ExternalEndpoint)!=null)external.Text=settings.ExternalEndpoint;
            addresses.Clear(); available = []; external.Visible = mode.Selected == 2; addresses.Visible = !external.Visible;
            try
            {
                if (!external.Visible)
                {
                    var all = Addresses();
                    // Radmin may use a non-private range. Reveal it only in explicit VPN mode.
                    available = mode.Selected == 1 ? all.Where(a => a.IsRadmin).ToArray() : [];
                    if (available.Count == 0) available = all.Where(LocalAddresses.IsPrivateLan).ToArray();
                }
                foreach (var address in available) addresses.AddItem($"{address.Adapter} · {address.Endpoint(settings.HostPort)}");
                status.Text = external.Visible ? LanCapability.Android
                    ? $"在樱花启动器建 UDP 隧道到 127.0.0.1:{settings.HostPort}，启用后填写节点地址。请让游戏保持在前台。"
                    : $"请将公网 UDP 端口转发到本机 {settings.HostPort}，再填写外部地址和端口。"
                    : available.Count == 0 ? "未找到可分享的地址，请检查网络或手动选择其他模式。" : "选择朋友能访问的网卡地址。";
            }
            catch (Exception ex) { UiError.Log("网卡读取失败",ex);status.Text = "读取网卡失败：请检查系统网络设置后重试；详情已写入日志。"; }
        }
        mode.ItemSelected += _ => { Refresh(); NativeUi.FocusLoop(page); };
        new UiAction(page.Footer, "返回", page.QueueFree);
        new UiAction(page.Footer, "复制连接地址", () =>
        {
            if (mode.Selected == 2)
            {
                if (!Endpoint.TryParse(external.Text, out var endpoint, out var error)) { status.Text = error; return; }
                settings.ExternalEndpoint = endpoint!.ToString();
                try { LanSession.Save(); } catch (Exception ex) { status.Text = UiError.ForUser(ex,"邀请地址未保存：请检查配置目录写入权限后重试；详情已写入日志。",detail=>UiError.Log("邀请地址保存失败",detail)); return; }
                DisplayServer.ClipboardSet(settings.ExternalEndpoint);
            }
            else
            {
                if (addresses.Selected < 0 || addresses.Selected >= available.Count) { status.Text = "请选择可访问的网卡。"; return; }
                DisplayServer.ClipboardSet(available[addresses.Selected].Endpoint(settings.HostPort));
            }
            status.Text="";LanCrew.Plugin.Toast(page,"地址已复制，将它发送给朋友即可。");
        });
        Refresh(); NativeUi.FocusLoop(page);
    }
}
