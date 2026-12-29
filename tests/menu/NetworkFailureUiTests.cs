using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using Sts2LanCoop.Mod;
using Sts2LanCoop.Core;

static partial class MenuTests
{
    static async Task NetworkFailureUiTests()
    {
        foreach(var reason in new[]{NetError.InvalidHandshake,NetError.VersionMismatch,NetError.ModMismatch,NetError.HandshakeTimeout,NetError.Timeout,NetError.LobbyFull}){
            Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);var page=Open(menu,LanPage.Join);
            const string marker="secret.invalid:65500 token=secret";
            object boxed=new NetErrorInfo(reason,false);
            var field=typeof(NetErrorInfo).GetField("_debugReason",Flags)!;field.SetValue(boxed,marker);
            var error=(NetErrorInfo)boxed;
            var failure=new ClientConnectionFailedException(error);
            Check((string?)field.GetValue(error)==marker && failure.Message.Contains(marker),"UI boundary marker not written to value-type error and exception");
            LanSession.JoinHandler=_=>Task.FromException(failure);
            var original=Console.Out;using var output=new StringWriter();
            try{Console.SetOut(output);await (Task)Invoke(Owner(page),"Join")!;}
            finally{Console.SetOut(original);}
            var shown=page.Status.Text;var logged=output.ToString();
            Check(LanSession.Joins==1 && shown=="连接失败："+NetworkDiagnosis.Describe(error),"actual Join catch missed safe classification");
            Check(logged.Contains("[LanCrew Net] "+shown) && !shown.Contains("secret") && !logged.Contains("secret"),"actual Join prompt/log leaked endpoint or exception");
            Check(!page.Busy && Field<object?>(Owner(page),"_joinCancellation")==null && Field<object?>(Owner(page),"_requestCancel")==null,"handshake failure skipped UI cleanup");
            Cancel(page);menu.Free();Node.Flush();
        }
        Pass("production LanPanel.Join failure catch: 6 native-shaped marked errors; safe classified prompt/log, cleanup and cancel; real NetErrorInfo separately verified in net suite");
        foreach(bool malformed in new[]{false,true}){
            Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);var page=Open(menu,LanPage.Join);
            const string marker="secret.invalid:65500 token=secret";int reserves=0;
            AdmissionTransport.WireReply=request=>{
                if(request.Operation=="reserve"){
                    reserves++;
                    var packet=AdmissionWire.Encode(new(){Error=marker,CrewVersion=malformed?marker:LanCrew.Plugin.Version});
                    Check(System.Text.Encoding.UTF8.GetString(packet).Contains(marker),"marked reservation reply missing marker");
                    return packet;
                }
                return AdmissionWire.Encode(new(){Session="new-room",NativeMessages=["A"]});
            };
            LanSession.JoinHandler=async stop=>{
                await AdmissionTransport.Request(menu.GetTree(),new("fixture.invalid",41234),new(){Operation="reserve"},stop);
                throw new Exception("rejected reservation reached native handshake");
            };
            var original=Console.Out;var originalError=Console.Error;using var output=new StringWriter();using var errors=new StringWriter();
            try{Console.SetOut(output);Console.SetError(errors);await (Task)Invoke(Owner(page),"Join")!;}
            finally{Console.SetOut(original);Console.SetError(originalError);AdmissionTransport.WireReply=null;}
            var shown=page.Status.Text;var logged=output+errors.ToString();
            Check(LanSession.Joins==1 && AdmissionTransport.Requests==2 && reserves==1,"Join did not reach marked reserve response");
            Check(shown==new AdmissionRequestException(!malformed).Message && shown.Contains("手动重试") && logged.Contains("[LanCrew Net] "+shown),"admission classification/advice missing at actual Join exit");
            Check(!shown.Contains("secret") && !logged.Contains("secret"),"reservation prompt/log leaked remote error or address");
            Check(!page.Busy && Field<object?>(Owner(page),"_joinCancellation")==null && Field<object?>(Owner(page),"_requestCancel")==null && Field<AdmissionMessage?>(Owner(page),"_inspected")==null,"reservation failure skipped UI cleanup");
            Cancel(page);menu.Free();Node.Flush();
        }
        Pass("production Join exit + production admission wire decoder: marked reserve rejection/version response safe in prompt and stdout/stderr; no handshake; cleanup retained (socket/session boundary substituted)");
        {
            Reset();var menu=NewMenu();MultiplayerUi.Attach(menu);var page=Open(menu,LanPage.Join);Edit(page,"_name").Text="";
            var original=Console.Out;using var output=new StringWriter();
            try{Console.SetOut(output);await (Task)Invoke(Owner(page),"Join")!;}
            finally{Console.SetOut(original);}
            Check(page.Status.Text=="昵称应为 1–24 个字符，不能包含控制字符。" && LanSession.Joins==0 && AdmissionTransport.Requests==0,"local validation was replaced by generic network advice");
            Edit(page,"_name").Text="本地校验";
            const string local="房间或模组环境已变化，请重新检查后加入。";
            LanSession.JoinHandler=_=>Task.FromException(new InvalidDataException(local));
            try{Console.SetOut(output);await (Task)Invoke(Owner(page),"Join")!;}
            finally{Console.SetOut(original);}
            Check(page.Status.Text==local && !page.Busy,"local checked-profile hint was lost");
            Cancel(page);menu.Free();Node.Flush();
        }
        Pass("local nickname and checked-profile validation hints unchanged at actual Join exit");
        await SyncPreflightFailureUiTests();
    }
    static async Task SyncPreflightFailureUiTests()
    {
        var platformBefore=LanCapability.Platform;
        try{
            foreach(var platform in new[]{"Windows","Linux","Android"})foreach(var entry in new[]{"Join","SyncMods"}){
                foreach(var kind in new[]{"reject","pending-error","json-type","json-path","id"}){
                    Reset();LanCapability.Platform=platform;
                    var menu=NewMenu();MultiplayerUi.Attach(menu);var page=Open(menu,LanPage.Join);var owner=Owner(page);
                    var beforeReads=ModSyncTransport.Reads;int responses=0,accepted=0;CancellationTokenSource? requestCancel=null;
                    ModSyncWorkflow.Handler=_=>{accepted++;return Task.FromResult(true);};
                    ModSyncTransport.WireReply=request=>{
                        responses++;requestCancel=Field<CancellationTokenSource?>(owner,"_requestCancel");
                        Check(page.Busy && requestCancel!=null && request.Operation=="info","preflight response was not requested by the busy page");
                        var packet=SyncResponseFixtures.Packet(request,kind);
                        Check(System.Text.Encoding.UTF8.GetString(packet).Contains(SyncResponseFixtures.Marker),"UI preflight packet missing synthetic address marker");
                        return packet;
                    };
                    var original=Console.Out;var originalError=Console.Error;
                    using var output=new StringWriter();using var errors=new StringWriter();var warnings=new List<string>();GD.WarningSink=warnings.Add;
                    try{Console.SetOut(output);Console.SetError(errors);await (Task)Invoke(owner,entry)!;}
                    finally{Console.SetOut(original);Console.SetError(originalError);GD.WarningSink=null;ModSyncTransport.WireReply=null;}
                    var shown=page.Status.Text;var logged=output+errors.ToString();
                    var expected=kind=="id"?"同步响应与请求编号不匹配。":new ModSyncRequestException(kind is "reject" or "pending-error").Message;
                    Check(responses==1 && ModSyncTransport.Reads==beforeReads+1 && ModSyncWorkflow.Checks==1 && accepted==0,"failed preflight bypassed production response processing or was accepted");
                    Check(AdmissionTransport.Requests==0 && LanSession.Joins==0,"failed preflight entered admission/reservation or native handshake boundary");
                    Check(shown==expected && warnings.Count==1 && warnings[0].Contains(expected) && logged.Contains("WARNING ") && logged.Contains(expected),"actual sync failure exit did not show/log fixed advice through GD.PushWarning");
                    Check(!SyncResponseFixtures.PrivateText(shown) && !SyncResponseFixtures.PrivateText(logged) && warnings.All(w=>!SyncResponseFixtures.PrivateText(w)),"sync preflight leaked remote marker to prompt/stdout/stderr/GD.PushWarning");
                    Check(!page.Busy && Field<object?>(owner,"_joinCancellation")==null && Field<object?>(owner,"_requestCancel")==null &&
                        Field<AdmissionMessage?>(owner,"_inspected")==null && Field<Endpoint?>(owner,"_inspectedEndpoint")==null && Edit(page,"_address").Editable,"failed preflight skipped page cleanup");
                    try{_ = requestCancel!.Token;throw new Exception("failed preflight request CTS was not disposed");}catch(ObjectDisposedException){}
                    Cancel(page);Check(Field<bool>(owner,"_disposed") && NativeUi.Top==null,"failed preflight page could not close");menu.Free();Node.Flush();
                }
                Pass($"production LanPanel.{entry} + production ModSyncTransport.Client response decoder/validator: {platform}, 5 marked preflight failures; prompt/stdout/stderr/GD.PushWarning safe; zero admission/reservation/handshake; CTS disposed, UI cleaned and close works (workflow/socket boundary substituted)");
            }
        }finally{LanCapability.Platform=platformBefore;ModSyncTransport.WireReply=null;GD.WarningSink=null;}
    }
}
