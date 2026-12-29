using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Godot;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

// Separate build of the UI harness: no workflow/Profile/Download/report substitutes.
static class SyncPreflightUiTests
{
    const BindingFlags Flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
    static T Field<T>(object owner,string name)=>(T)owner.GetType().GetField(name,Flags)!.GetValue(owner)!;
    static readonly Pump Context=new();
    static void Main()
    {
        SynchronizationContext.SetSynchronizationContext(Context);
        Console.WriteLine("BOUNDARY production LanPanel, both preflight workflows, Profile/Request/Poll/Download, wire/body checks, comparison and Android report I/O; only ENet/engine/local inventory/admission/session are inert fixtures; no sockets or game/user-data access.");
        foreach(var platform in new[]{"Windows","Linux","Android"})foreach(var entry in new[]{"Join","SyncMods"})
            foreach(var kind in new[]{"unavailable","body-json-path","body-json-type"})Case(platform,entry,kind);
        foreach(var platform in new[]{"Windows","Linux","Android"})Case(platform,"Join","matched");
        LocalValidation();
        NativeDialogs();
        Console.WriteLine("PASS full preflight targeted total=18 failures/check-only + 3 matching controls + local validation; all temporary network clients disposed, zero external I/O/install/apply/quit calls");
    }
    static void NativeDialogs()
    {
        var tree=World.Tree;
        var path="fixture://备份/"+new string('a',1200)+"/progress.save";
        var changes=string.Concat(Enumerable.Repeat("仅接受可信主机的模组代码。[b]禁止解析[/b]",80));
        ConfirmationDialog.Approve=false;
        foreach(var (w,h) in new[]{(480,320),(800,600),(1920,1080)})
        {
            tree.Viewport.VisibleSize=new(w,h);
            foreach(var enabled in new[]{false,true})
            {
                var dialog=NativeConfirmation.Unlocks(enabled,path);
                tree.Root.AddChild(dialog);NativeConfirmation.Show(tree.Root,dialog);
                var text=Inspect(dialog);
                Check(text.EndsWith(path) && text.Contains("关闭其他游戏实例") && text.Contains("保留原文件备份"),"unlock warning or path lost");
                Check(dialog.GetOkButton().Text==(enabled?"立即合并一次":"备份并开启") && dialog.GetCancelButton().Text=="取消","unlock actions");
                Check(dialog.Extras.Count==(enabled?1:0) && (!enabled || dialog.Extras.Single() is ({Text:"关闭自动共用"},"disable")),"disable action");
                dialog.Free();
            }
            Check(!ModSyncWorkflow.Confirm(tree.Root,"恢复联机前模组",changes,default).GetAwaiter().GetResult(),"cancel confirmed");
            var sync=tree.Root.GetChildren().OfType<ConfirmationDialog>().Single();
            Check(Inspect(sync)==changes && sync.GetCancelButton().Text=="稍后" && sync.IsQueuedForDeletion(),"sync cancel/text");
            Node.Flush();
            var choose=typeof(ModSyncWorkflow).GetMethod("Choose",BindingFlags.Static|BindingFlags.NonPublic)!;
            Check(((Task<int>)choose.Invoke(null,[tree.Root,changes,true,CancellationToken.None])!).GetAwaiter().GetResult()==-1,"cancel selected source");
            sync=tree.Root.GetChildren().OfType<ConfirmationDialog>().Single();
            Check(Inspect(sync).Contains("确认后才开始获取文件") && sync.GetNode<VBoxContainer>("Details").GetChildren().OfType<OptionButton>().Single() is {FitToLongestItem:false,ClipText:true},"source picker overflow");
            Node.Flush();
            Console.WriteLine($"PASS native confirmation requests {w}x{h}: unlock off/on + disable, long path, sync cancel + Steam choice, plain wrapping scroll");

            string Inspect(ConfirmationDialog dialog)
            {
                var size=dialog.Requested;
                Check(size.X==Math.Min(w-32,900) && size.Y==Math.Min(h-80,500) && dialog.MinSize==size,"popup outside viewport");
                var label=dialog.GetNode<VBoxContainer>("Details").GetChildren().OfType<RichTextLabel>().Single();
                Check(!label.BbcodeEnabled && label.SelectionEnabled && label.ScrollActive && label.AutowrapMode==TextServer.AutowrapMode.WordSmart && label.CustomMinimumSize==default && label.SizeFlagsVertical==Control.SizeFlags.ExpandFill,"unreachable content");
                return label.Text;
            }
        }
        ConfirmationDialog.Approve=true;
    }
    static void Reset(string platform)
    {
        LanCapability.Platform=platform;LanSession.Active=false;
        LanSession.Settings=new(){PlayerId=8001,PlayerName="预检测试",HostPort=41234,RecentConnections=["fixture.invalid:41234"]};
        LanSession.JoinHandler=null;LanSession.Joins=0;LanSession.JoinBlock=null;LanSession.HostBlock=null;SavedRolePicker.Handler=null;
        AdmissionTransport.Requests=0;AdmissionTransport.WireReply=null;
        AdmissionTransport.Handler=_=>Task.FromResult(new AdmissionMessage{Session="new-room",NativeMessages=["A"]});
        ENetConnection.Reset();ConfirmationDialog.Titles.Clear();ConfirmationDialog.Approve=true;
        ModSyncInventory.Scans=0;ModSyncInventory.ScannedHost=null;
        ModSyncInventory.LocalMods=[SyncResponseFixtures.Profile().Mods[0]];
        if(Directory.Exists(ModSyncInventory.Storage))Directory.Delete(ModSyncInventory.Storage,true);
    }
    static (NMultiplayerSubmenu Menu,NativePage Page,object Owner) Open()
    {
        var menu=new NMultiplayerSubmenu{Name="Multiplayer",Size=new(1920,1080)};
        var original=new VBoxContainer{Name="ButtonContainer"};original.AddChild(new Button{Text="Native"});menu.AddChild(original);
        World.Tree.Root.AddChild(menu);MultiplayerUi.Attach(menu);
        menu.GetNode<Button>("LanCards/CardLayout/JoinLan").EmitPressed();var page=menu.GetNode<NativePage>("LanCoopPanel");
        return(menu,page,page.CloseRequested!.Target!);
    }
    static void Run(object owner,string entry)
    {
        var task=(Task)owner.GetType().GetMethod(entry,Flags)!.Invoke(owner,null)!;
        var watch=Stopwatch.StartNew();
        while(!task.IsCompleted){Check(watch.Elapsed.TotalSeconds<15,"preflight did not finish");Context.Drain();World.Tree.Tick();Thread.Sleep(1);}
        Context.Drain();task.GetAwaiter().GetResult();
    }
    static void Case(string platform,string entry,string kind)
    {
        Reset(platform);bool matched=kind=="matched",invalid=kind.StartsWith("body-json");
        if(matched)ModSyncInventory.LocalMods=SyncResponseFixtures.Profile().Mods.Select(m=>m with{Unavailable=""}).ToList();
        var (menu,page,owner)=Open();CancellationTokenSource? cancellation=null;
        var body=SyncResponseFixtures.ProfileBody(kind);var host=SyncResponseFixtures.Profile();int infos=0,chunks=0;
        Check(SyncResponseFixtures.PrivateText(System.Text.Encoding.UTF8.GetString(body)),"profile body fixture has no marked host error");
        ENetConnection.Reply=request=>{
            cancellation=Field<CancellationTokenSource?>(owner,"_requestCancel");
            Check(page.Busy && cancellation!=null,"body request outside busy page");
            if(request.Operation=="info"){
                infos++;return SyncTransferWire.Encode(request with{Revision=host.Revision,Size=body.Length,Hash=ModSyncRules.Digest(body)});
            }
            Check(request.Operation=="profile" && request.Revision==host.Revision,"unexpected download/reservation request");
            chunks++;return SyncTransferWire.Encode(request with{Data=body.AsSpan((int)request.Offset,Math.Min(SyncTransferWire.ChunkSize,body.Length-(int)request.Offset)).ToArray()});
        };
        var original=Console.Out;var originalError=Console.Error;using var output=new StringWriter();using var errors=new StringWriter();
        var warnings=new List<string>();GD.WarningSink=warnings.Add;
        try{Console.SetOut(output);Console.SetError(errors);Run(owner,entry);}
        finally{Console.SetOut(original);Console.SetError(originalError);GD.WarningSink=null;ENetConnection.Reply=null;}
        var shown=page.Status.Text;var logged=output+errors.ToString();
        Check(infos==1 && chunks>0 && ENetConnection.Requests.All(r=>r.Operation is "info" or "profile"),"failed to reach body after valid info or issued package request");
        Check(!SyncResponseFixtures.PrivateText(shown+logged) && warnings.All(w=>!SyncResponseFixtures.PrivateText(w)),"remote body marker leaked to actual prompt/stdout/stderr/GD.PushWarning");
        bool downloadRefusal=!matched&&!invalid&&(platform=="Windows" || platform=="Android"&&entry=="SyncMods");
        if(invalid || downloadRefusal){
            var expected=invalid?ModSyncTransport.Client.InvalidProfile:"网络夹具："+ModSyncTransport.Client.RemoteUnavailable;
            Check(shown==expected && warnings.Count==1 && warnings[0].Contains(expected) && logged.Contains("WARNING "),"production failure exit missing fixed local reason/advice");
            Check(!warnings[0].Contains("JsonException") && !warnings[0].Contains(" ---> "),"body error retained inner exception");
        }else{
            Check(warnings.Count==0,"normal difference/matching check emitted warning");
            if(!matched)Check(shown.Contains(platform=="Linux"?"仅支持检查":"连接前模组检查未通过"),"normal check-only comparison changed");
        }
        Check(ModSyncInventory.Scans==(invalid?0:1),"preflight body validation/local scan ordering changed");
        Check(ConfirmationDialog.Titles.Count==(downloadRefusal?1:0),"unexpected dialog/application path");
        Check(AdmissionTransport.Requests==(matched?1:0) && LanSession.Joins==(matched?1:0),"failed preflight entered reservation/handshake or matching control blocked");
        Check(ENetConnection.Created==(downloadRefusal?2:1) && ENetConnection.Destroyed==ENetConnection.Created && ENetConnection.Disposed==ENetConnection.Created && ENetConnection.Disconnects==ENetConnection.Created,"preflight or refusal connection not disposed");
        var report=Path.Combine(ModSyncInventory.Storage,"last-comparison.json");
        Check(File.Exists(report)==(platform=="Android"&&!invalid),"report written before valid body or Android comparison skipped");
        if(File.Exists(report)){
            var text=File.ReadAllText(report);Check(!SyncResponseFixtures.PrivateText(text),"actual Android report retained host error");
            using var doc=JsonDocument.Parse(text);var changes=doc.RootElement.GetProperty("Changes");
            Check(changes.GetArrayLength()==(matched?0:1),"Android report comparison changed");
            if(!matched)Check(changes[0].GetProperty("Target").GetProperty("Unavailable").GetString()==ModSyncTransport.Client.RemoteUnavailable,"Android report did not retain fixed local replacement");
            Check(ModSyncInventory.ScannedHost!.Mods[1].Unavailable==ModSyncTransport.Client.RemoteUnavailable,"Android scan received unnormalized host profile");
            Directory.CreateDirectory("report-evidence");File.Copy(report,Path.Combine("report-evidence",$"Android-{entry}-{kind}.json"),true);
        }
        Check(!page.Busy && Field<object?>(owner,"_requestCancel")==null && Field<object?>(owner,"_joinCancellation")==null && Field<AdmissionMessage?>(owner,"_inspected")==null && Field<Endpoint?>(owner,"_inspectedEndpoint")==null,"page retained busy/cancel/inspection state");
        try{_ = cancellation!.Token;throw new Exception("request CTS not disposed");}catch(ObjectDisposedException){}
        if(!matched){
            Check(Field<LineEdit>(owner,"_address").Editable,"page input not restored");
            while(NativeUi.Top is {} top && top!=page){Check(NativeUi.HandleInput(new InputEvent{Cancel=true}),"detail modal cannot close");Node.Flush();}
            Check(NativeUi.Top==page && NativeUi.HandleInput(new InputEvent{Cancel=true}),"failed preflight page cannot close");Node.Flush();
        }
        menu.Free();Node.Flush();Check(Field<bool>(owner,"_disposed") && NativeUi.Top==null,"page not disposed");
        Directory.CreateDirectory("preflight-observations");
        File.WriteAllText(Path.Combine("preflight-observations",$"{platform}-{entry}-{kind}.log"),
            $"OBSERVED_STATUS: {shown}\nSTDOUT:\n{output}\nSTDERR:\n{errors}\nGD.PushWarning:\n{string.Join("\n",warnings)}\n");
        Console.WriteLine($"PASS full production preflight {platform} {entry} {kind}: info={infos} body={chunks}; fixed/safe prompt+stdout+stderr+GD.PushWarning; report={(File.Exists(report)?"verified":"absent")}; admission/session={(matched?"positive control":"zero")}; clients/CTS/page cleaned");
    }
    static void LocalValidation()
    {
        Reset("Android");ModSyncInventory.LocalMods[0]=ModSyncInventory.LocalMods[0] with{Unavailable="本机夹具权限不足，请检查启动器目录。"};
        var (menu,page,owner)=Open();var body=SyncResponseFixtures.ProfileBody("unavailable");
        ENetConnection.Reply=request=>SyncTransferWire.Encode(request.Operation=="info"
            ?request with{Revision="fixture-revision",Size=body.Length,Hash=ModSyncRules.Digest(body)}:request with{Data=body});
        var original=Console.Out;var originalError=Console.Error;using var output=new StringWriter();using var errors=new StringWriter();var warnings=new List<string>();GD.WarningSink=warnings.Add;
        try{Console.SetOut(output);Console.SetError(errors);Run(owner,"Join");}finally{Console.SetOut(original);Console.SetError(originalError);GD.WarningSink=null;ENetConnection.Reply=null;}
        Check(page.Status.Text.Contains("本机夹具权限不足") && AdmissionTransport.Requests==0 && LanSession.Joins==0,"local Android validation hint lost");
        Check(!File.Exists(Path.Combine(ModSyncInventory.Storage,"last-comparison.json")),"local validation bypassed before report");
        Check(ENetConnection.Disposed==ENetConnection.Created && !page.Busy && Field<object?>(owner,"_requestCancel")==null,"local failure cleanup missed");
        menu.Free();Node.Flush();Console.WriteLine("PASS production Android local unreadable-file hint retained before report/admission; no host marker in captured output");
        Check(!SyncResponseFixtures.PrivateText(output+errors.ToString()+page.Status.Text) && warnings.All(w=>!SyncResponseFixtures.PrivateText(w)),"local failure retained remote body marker");
        File.WriteAllText(Path.Combine("preflight-observations","Android-Join-local-validation.log"),
            $"OBSERVED_STATUS: {page.Status.Text}\nSTDOUT:\n{output}\nSTDERR:\n{errors}\nGD.PushWarning:\n{string.Join("\n",warnings)}\n");
    }
    sealed class Pump:SynchronizationContext
    {
        readonly ConcurrentQueue<(SendOrPostCallback Callback,object? State)> queue=new();
        public override void Post(SendOrPostCallback callback,object? state)=>queue.Enqueue((callback,state));
        internal void Drain(){while(queue.TryDequeue(out var work))work.Callback(work.State);}
    }
}
