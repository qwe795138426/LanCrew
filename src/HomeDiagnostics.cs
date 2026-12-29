using Godot;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

namespace LanCrew;
public static partial class Plugin
{
    // On-demand diagnostics entry. Opening performs no network probe and builds no other hidden page.
    internal static void OpenDiagnostics(Node menu)
    {
        if(menu.HasNode("LanHomeDiagnostics") || NativeUi.Top!=null)return;
        NativePage? page=null;
        try
        {
            page=new NativePage{Name="LanHomeDiagnostics",Heading="网络诊断与模组检查",CanCancelBusy=true};
            menu.AddChild(page);
            CancellationTokenSource? pending=null;
            bool disposed=false;
            void Cancel(){disposed=true;pending?.Cancel();}
            void Close(){
                if(disposed)return;
                if(page.Busy){pending?.Cancel();return;}
                disposed=true;page.QueueFree();
            }
            page.CloseRequested=Close;
            page.TreeExiting+=Cancel;
            var status=page.Status;status.Visible=true;status.Text="尚未检查。网络操作仅在点击后执行。";
            var settings=Settings;
            var local=new Label{AutowrapMode=TextServer.AutowrapMode.WordSmart,SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};
            local.BeginBulkThemeOverride();
            local.AddThemeFontSizeOverride("font_size",23);
            local.AddThemeColorOverride("font_color",new Color("e1eae3"));
            local.EndBulkThemeOverride();
            local.Text=$"本机 UDP 监听：{settings.HostPort}　·　公网邀请地址：{(string.IsNullOrWhiteSpace(settings.ExternalEndpoint)?"未设置":"已设置（仅在邀请页手动查看）")}\n"+
                $"{(Active?"已在房间：实时网络样本见同行面板，此处不主动探测。":"尚未连接房间：暂无实时网络样本，不自动探测外部主机。")}\n"+
                "FRP 公网可达性无法自动验证；请用实际好友连接或保留主机日志核对。";
            page.Body.AddChild(local);
            var result=NativeUi.Label(page.Body,"",22);
            result.Visible=false;result.Name="DiagnosticsResult";
            NativeUi.Label(page.Body,"模组检查 · 输入房主地址后手动检查，不会自动加入或修改文件",24,true);
            var address=NativeUi.Input(page.Body,"",260);
            address.PlaceholderText="房主地址:端口，也可粘贴完整邀请";address.Name="DiagnosticsAddress";
            var checkMods=new UiAction(page.Body,LanCapability.Android?"检查主机模组":LanCapability.Linux?"仅检查模组差异":"检查模组差异",()=>_=InspectMods(),"DiagnosticsMods");
            checkMods.Disabled=!LanCapability.CanInspectMods;
            if(!LanCapability.CanInspectMods)status.Text="当前平台不支持模组检查；可手动核对双方版本与启用状态。";
            NativeUi.Label(page.Body,"诊断只读取本机配置与已有网络样本；不会连接外部主机或记录真实地址。",21);
            async Task InspectMods()
            {
                if(disposed || page.Busy || !LanCapability.CanInspectMods)return;
                if(!Endpoint.TryParse(address.Text,out var endpoint,out var error)){status.Text=error;return;}
                page.Busy=true;pending=new CancellationTokenSource();status.Text="正在读取房主与本机模组资料……";
                var stop=pending.Token;var owner=Settings.PlayerId;var scope=RunStorage.Scope;
                try{
                    var ok=await ModSyncWorkflow.Check(menu,endpoint!,text=>{if(!disposed)status.Text=text;},stop);
                    stop.ThrowIfCancellationRequested();
                    if(disposed)return;
                    if(Settings.PlayerId!=owner || RunStorage.Scope!=scope){status.Text="身份或配置档已变化，已取消本次检查。";return;}
                    status.Text=ok?"模组检查通过：可在加入页手动连接。":"模组检查完成：请按上方差异手动调整后重试。";
                }
                catch(OperationCanceledException){if(!disposed)status.Text="模组检查已取消，未改动任何文件。";}
                catch(Exception ex){
                    if(!disposed)status.Text=UiError.ForUser(ex,"模组检查未完成：请核对地址、网络与双方版本后重试；详情已写入日志。",detail=>UiError.Log("模组检查失败",detail));
                }
                finally{
                    pending?.Dispose();pending=null;
                    if(!disposed){page.Busy=false;NativeUi.FocusLoop(page);}
                }
            }
            new UiAction(page.Footer,"返回",Close,"DiagnosticsBack");
            new UiAction(page.Footer,"开局检查（仅本机）",()=>{
                if(disposed||page.Busy)return;
                try{
                    var text=Preflight();result.Text=text;result.Visible=true;
                    status.Text=Active?"已生成本机检查摘要，未发起网络连接。":"尚未连接房间；进入房间后可查看完整诊断。";
                    NativeUi.FocusLoop(page);
                }catch(Exception ex){
                    status.Text=UiError.ForUser(ex,"本机检查未完成：请稍后重试；详情已写入日志。",detail=>UiError.Log("开局检查失败",detail));
                }
            },"DiagnosticsPreflight");
            NativeUi.FocusLoop(page);
        }
        catch(Exception ex)
        {
            UiError.Log("无法打开诊断面板",ex);
            page?.QueueFree();
            NativeUi.Notice(menu,"网络诊断与模组检查",UiError.ForUser(ex,"无法打开诊断面板：请返回后重试；详情已写入日志。"));
        }
    }
}
