using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static readonly List<(ulong Target,ReloadFrame Frame)> sentDeparture=[];
    static TaskCompletionSource? nextDepartureFrame;
    static int displays,failedDepartureSends;
    static bool failDepartureCancel;
    static long? departureTime;
    static bool DepartureClock(ref long __result){if(departureTime is not {} now)return true;__result=now;return false;}
    static bool DepartureWarning(Exception __0){Console.WriteLine("EXPECTED departure warning: "+__0.Message);return false;}
    static bool CaptureToGuest(ulong __0,byte[] __1,int __2,NetTransferMode __3){
        Check(__2==__1.Length && __3==NetTransferMode.Reliable,"unreliable notice");var frame=ReloadWire.Decode(__1);
        if(failDepartureCancel && __0==2 && frame.Operation=="room-stay"){failedDepartureSends++;throw new IOException("TEST_ROOM_STAY_SEND_FAILED (guest 2 remains online)");}
        sentDeparture.Add((__0,frame));return false;
    }
    static bool CaptureToHost(byte[] __0,int __1,NetTransferMode __2){
        Check(__1==__0.Length && __2==NetTransferMode.Reliable && displays>0,"receipt before display or unreliable receipt");sentDeparture.Add((1,ReloadWire.Decode(__0)));return false;
    }
    static bool NextDepartureFrame(ref Task __result){nextDepartureFrame=new();__result=nextDepartureFrame.Task;return false;}
    static bool DisplayDeparture(){displays++;return false;}
    // Keep the production pause-menu Prefix/Guard; replace saving, scene exit and UI rendering.
    static int ordinarySaves,ordinaryExits;
    static string? ordinaryExitNotice;
    static bool OrdinaryExitNotice(string __2){ordinaryExitNotice=__2;return false;}
    static TaskCompletionSource<VerifiedSave>? ordinarySave;
    static Action? ordinaryReturn;
    static bool OrdinarySave(ref Task<VerifiedSave> __result){ordinarySaves++;__result=ordinarySave?.Task??Task.FromResult<VerifiedSave>(null!);return false;}
    static bool OrdinaryReturn(ref Task __result){ordinaryExits++;ordinaryReturn?.Invoke();__result=Task.CompletedTask;return false;}
    static bool MultiplayerExit(ref bool __result){__result=false;return false;}
    static bool PressSaveExit()=>(bool)AccessTools.Method(typeof(SaveExitGuard),"Prefix").Invoke(null,[null])!;
    static void OrdinaryExitHarness(bool install){
        var hooks=new[]{(AccessTools.Method(typeof(SaveLibrary),"EnsureSaved"),nameof(OrdinarySave)),
            (AccessTools.Method(typeof(SaveExitGuard),"NGameReturn"),nameof(OrdinaryReturn)),
            (AccessTools.Method(typeof(NativeUi),"Notice"),nameof(OrdinaryExitNotice)),
            (AccessTools.PropertyGetter(typeof(RunStorage),"Solo"),nameof(MultiplayerExit))};
        foreach(var (method,hook) in hooks)
            if(install)Hooks.Patch(method,prefix:new HarmonyMethod(typeof(Tests),hook));
            else Hooks.Unpatch(method,HarmonyPatchType.Prefix,Hooks.Id);
    }
    static ReturnAddress? capturedOffer;static Func<bool>? stillOld;static int capturedOfferCount;
    static bool CaptureOffer(ReturnAddress address,Func<bool> sameGeneration){capturedOffer=address;capturedOfferCount++;stillOld=sameGeneration;return false;}
    static void ClientDisconnectEvents(){
        Test("actual client service event binding: save intent before End, reject duplicate and late service/generation",_=>{
            var hooks=new[]{(typeof(ClientReturn),"Offer",nameof(CaptureOffer)),(typeof(ENetClient),"SendMessageToHost",nameof(CaptureToHost)),(typeof(ClientReturn),"ShowNotice",nameof(DisplayDeparture))};
            foreach(var (type,m,h) in hooks)Hooks.Patch(AccessTools.Method(type,m),prefix:new HarmonyMethod(typeof(Tests),h));
            var gen=AccessTools.Field(typeof(LanSession),"_generation");
            var client=Blank<NetClientGameService>();AccessTools.PropertySetter(client.GetType(),"NetClient").Invoke(client,[Blank<ENetClient>()]);
            var other=Blank<NetClientGameService>();var signal=AccessTools.Field(client.GetType(),"Disconnected");
            Action<NetErrorInfo> Bind(NetClientGameService service,int generation){
                AdmissionTransport.Reset();ClientReturn.NewSession();capturedOffer=null;capturedOfferCount=0;
                AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);gen.SetValue(null,generation);
                var seat=new JoinedSeat(new("test.invalid",4567),Guid.NewGuid().ToString("N"),AdmissionTransport.Session,2,8102,"fixture");
                LanSession.BindClient(service,generation,seat);return (Action<NetErrorInfo>)signal.GetValue(service)!;
            }
            try {
                var stale=Bind(other,10);var lost=Bind(client,11);var room=AdmissionTransport.Session;
                stale(new(NetError.Timeout,false));Check(LanSession.Active && capturedOffer==null,"old service ended new room");
                var f=new ReloadFrame{Session=room,Operation="room-rebuild",Index=1,Request=Guid.NewGuid().ToString("N"),Epoch=QuickReload.Epoch};
                void FromHost(ReloadFrame data){var bytes=ReloadWire.Encode(data);ReloadRouting.Route(client,1,ref bytes);}
                FromHost(f);FromHost(f with{Operation="room-leaving"});lost(new(NetError.Quit,false));
                Check(!LanSession.Active && LanSession.ClientService==null && capturedOffer?.Seat.Session==room && capturedOffer.NextRoom==f.Request && stillOld!(),"intent lost at End/reset");
                var valid=stillOld!;var fresh=Bind(other,12);lost(new(NetError.Timeout,false));Check(!valid() && capturedOffer==null && LanSession.Active,"late duplicate affected replacement room");
                fresh(new(NetError.Quit,false));Check(capturedOffer==null && !LanSession.Active,"ordinary remote quit offered a rebuild");
                Bind(client,13)(new(NetError.NoInternet,false));Check(capturedOffer?.Reason==Departure.Interrupted && !LanSession.Active,"network loss not offered");
                Check(capturedOffer!.Diagnostic?.Contains("网络不可用")==true && capturedOffer.Message.Contains("不能据此定位") && !capturedOffer.Message.Contains("test.invalid"),"return offer lost safe native diagnosis");
                Bind(client,14)(new(NetError.Quit,true));Check(capturedOffer==null && !LanSession.Active,"voluntary exit offered return");
                var ordinary=Bind(client,15);
                f=f with{Session=AdmissionTransport.Session,Request=Guid.NewGuid().ToString("N")};
                FromHost(f);FromHost(f with{Operation="room-leaving"});FromHost(f with{Operation="room-stay"});
                ordinary(new(NetError.Quit,false));
                Check(capturedOffer==null && !LanSession.Active,"ordinary quit after revoked closing notice offered rebuild");
                // Reuse the same managed service to exercise generation checks independently
                // of reference identity. Replay a captured invocation after each rebind.
                var retired=ordinary;
                for(int i=0;i<32;i++){
                    var current=Bind(client,16+i);var seat=ClientReturn.LastSeat;
                    retired(new(NetError.Timeout,false));
                    Check(LanSession.Active && LanSession.ClientService==client && ClientReturn.LastSeat==seat && capturedOfferCount==0 &&
                        current.GetInvocationList().Length==1 && Equals(signal.GetValue(client),current),"old timeout disturbed replacement or its listener");
                    bool voluntary=i%2==0;
                    current(new(voluntary?NetError.Quit:NetError.Timeout,voluntary));current(new(NetError.Timeout,false));
                    Check(!LanSession.Active && signal.GetValue(client)==null && capturedOfferCount==(voluntary?0:1),"listener leaked or duplicate return offered");
                    retired=current;
                }
                Console.WriteLine("PASS 32 client rebinds: retired timeout before live quit/loss; duplicate after; one listener live and zero after End");
                var diagnosis=AccessTools.Method(typeof(NetworkDiagnosis),"Describe");
                foreach(int fault in new[]{1,2}){
                    var callback=Bind(client,47+fault);var original=Console.Out;
                    using var output=fault==2?new FailingNetworkLog():new StringWriter();
                    if(fault==1)Hooks.Patch(diagnosis,prefix:new HarmonyMethod(typeof(Tests),nameof(FailNetworkDiagnosis)));
                    try{Console.SetOut(output);callback(MarkedNativeError(NetError.Timeout));callback(MarkedNativeError(NetError.Timeout));}
                    finally{Console.SetOut(original);if(fault==1)Hooks.Unpatch(diagnosis,HarmonyPatchType.Prefix,Hooks.Id);}
                    Check(!LanSession.Active && LanSession.ClientService==null && capturedOffer?.Reason==Departure.Interrupted && capturedOfferCount==1,"diagnosis/log failure skipped End/Offer or duplicated callback");
                    Check(!capturedOffer!.Message.Contains("secret") && !output.ToString().Contains("secret"),"client diagnostic fault leaked marker");
                    Console.WriteLine($"PASS client advisory fault={fault}: End completed, manual Offer once, native debug and exception markers absent");
                }
            }finally{foreach(var (t,m,_) in hooks)Hooks.Unpatch(AccessTools.Method(t,m),HarmonyPatchType.Prefix,Hooks.Id);ClientReturn.NewSession();AdmissionTransport.Reset();}
        });
    }
    static void DepartureTests(){
        Test("confirmed departure control route: two guests, cancel/replay, timeout, room switch, voluntary vs loss vs real host exit",_=>{
            var host=GameBuild.Host();var transport=new ENetHost(host);AccessTools.Field(host.GetType(),"_netHost").SetValue(host,transport);
            var client=Blank<NetClientGameService>();AccessTools.PropertySetter(client.GetType(),"NetClient").Invoke(client,[Blank<ENetClient>()]);
            AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[host]);AccessTools.PropertySetter(typeof(LanSession),"ClientService").Invoke(null,[client]);
            AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[true]);AdmissionTransport.Reset();
            var room=AdmissionTransport.Session;var seat=new JoinedSeat(new("fixture.invalid",1234),Guid.NewGuid().ToString("N"),room,2,9002,"local");ClientReturn.Remember(seat);
            const ulong epoch=0;
            var patches=new[]{(typeof(ENetHost),"SendMessageToClient",nameof(CaptureToGuest)),(typeof(ENetClient),"SendMessageToHost",nameof(CaptureToHost)),
                (typeof(RoomDeparture),"NextFrame",nameof(NextDepartureFrame)),(typeof(ClientReturn),"ShowNotice",nameof(DisplayDeparture)),
                (typeof(RoomDeparture),"Now",nameof(DepartureClock)),(typeof(AdmissionTransport),"Warn",nameof(DepartureWarning))};
            foreach(var (type,method,hook) in patches)Hooks.Patch(AccessTools.Method(type,method),prefix:new HarmonyMethod(typeof(Tests),hook));
            OrdinaryExitHarness(true);
            foreach(var id in new[]{2UL,3UL})AdmissionTransport.Register(new SlotReservations().Reserve(8000+id,id,"guest",[1]),AddPeer(host,id));
            void Packet(INetGameService service,ulong sender,ReloadFrame f){var bytes=ReloadWire.Encode(f);Check(!ReloadRouting.Route(service,sender,ref bytes),"notice escaped to native game messages");}
            ReturnAddress? Loss(NetError error,bool self=false)=>RoomDeparture.OnDisconnect(seat,new(error,self));
            void Step(){var frame=nextDepartureFrame;nextDepartureFrame=null;frame!.SetResult();}
            try {
                Check(Loss(NetError.Quit)==null && Loss(NetError.Timeout)?.Reason==Departure.Interrupted && Loss(NetError.Timeout,true)==null,"ordinary leave/loss");
                foreach(var restart in new[]{false,true}){
                    displays=0;sentDeparture.Clear();var delivery=RoomDeparture.Notify(host,restart,default);
                    var f=sentDeparture[0].Frame;Check(sentDeparture.Select(x=>x.Target).SequenceEqual([2UL,3UL]) && !delivery.IsCompleted,"host did not wait for both receipts");
                    sentDeparture.Clear();Packet(client,1,f with{Epoch=epoch+1});Packet(client,2,f);Packet(client,1,f with{Session=Guid.NewGuid().ToString("N")});
                    Packet(Blank<NetClientGameService>(),1,f);Check(sentDeparture.Count==0 && displays==0,"stale/spoof notice displayed");
                    Packet(client,1,f);Packet(client,1,f);Check(displays==1 && sentDeparture.Count==2,"duplicate notice or missing re-ack");
                    Check(Loss(NetError.Quit)==null,"mere announcement misclassified a quit");
                    var ack=sentDeparture[0].Frame;Packet(host,2,ack);Packet(host,2,ack);Packet(host,3,ack with{Index=ack.Index+1});Packet(host,3,ack with{Request=Guid.NewGuid().ToString("N")});Packet(host,4,ack);
                    Step();Check(!delivery.IsCompleted && sentDeparture.All(x=>x.Target==1),"stale/duplicate receipt advanced barrier");
                    Packet(host,3,ack);Step();var commit=sentDeparture.Last().Frame;Check(commit.Operation=="room-leaving" && !delivery.IsCompleted,"host skipped commit receipt");
                    Packet(host,2,ack);Packet(host,3,ack);Step();Check(!delivery.IsCompleted,"display receipt used as commit");
                    Packet(client,1,commit with{Request=Guid.NewGuid().ToString("N")});Check(Loss(NetError.Quit)==null,"foreign commit armed");
                    Packet(client,1,commit);var armed=sentDeparture.Last().Frame;Packet(host,2,armed);Step();
                    ordinarySaves=ordinaryExits=0;
                    Check(!PressSaveExit() && ordinarySaves==0 && ordinaryExits==0 && !delivery.IsCompleted && RoomDeparture.Notifying,
                        "ordinary pause exit bypassed missing second closing receipt");
                    Packet(host,3,armed);Step();
                    var done=delivery.GetAwaiter().GetResult();Check(done.Delivered && done.NextRoom==f.Request,"commit not delivered");
                    var address=Loss(NetError.Quit)!;
                    Check(address.NextRoom==done.NextRoom && address.Reason==(restart?Departure.Restart:Departure.Rebuild) && address.Message.Contains("手动"),"wrong departure type");
                    Check(Loss(NetError.Timeout)?.Reason==Departure.Interrupted && Loss(NetError.Quit,true)==null && Loss(NetError.HostAbandoned)==null && Loss(NetError.Kicked)==null && Loss(NetError.StateDivergence)==null,"network/abandon/kick/self mislabeled");
                    done.Dispose();var cancel=sentDeparture.Last().Frame;Packet(client,1,cancel);Packet(client,1,f);Packet(client,1,commit);
                    Check(Loss(NetError.Quit)==null && displays==1,"late notice resurrected cancelled exit");
                }
                departureTime=System.Environment.TickCount64;
                foreach(var restart in new[]{false,true})foreach(var sendFails in new[]{false,true}){
                    using var cancel=new CancellationTokenSource();
                    sentDeparture.Clear();ordinarySaves=ordinaryExits=failedDepartureSends=0;ordinaryExitNotice=null;
                    NetError? actualExit=null;ReturnAddress? ordinaryOffer=null;
                    ReturnAddress? SlowerClientQuit(){
                        departureTime-=1000; // client elapsed clock trails host by 1s; covered by the safety margin
                        try{return Loss(NetError.Quit);}finally{departureTime+=1000;}
                    }
                    ordinaryReturn=()=>{actualExit=NetError.Quit;ordinaryOffer=SlowerClientQuit();};
                    var online=AdmissionTransport.OnlineGuest(2);
                    var blocked=RoomDeparture.Notify(host,restart,cancel.Token);var f=sentDeparture[0].Frame;
                    departureTime+=3500; // display near the first-phase timeout, not at send time
                    Packet(client,1,f);var ack=sentDeparture.Last().Frame;Packet(host,2,ack);Packet(host,3,ack);Step();
                    var closing=sentDeparture.Last().Frame;Packet(client,1,closing);var armed=sentDeparture.Last().Frame;Packet(host,2,armed);Step();
                    var closingAt=departureTime;
                    Check(armed.Operation=="room-confirmed" && !blocked.IsCompleted && Loss(NetError.Quit)?.Reason==(restart?Departure.Restart:Departure.Rebuild),"fixture did not arm first guest");
                    Check(!PressSaveExit() && actualExit==null && ordinaryOffer==null && ordinarySaves==0 && !blocked.IsCompleted,"ordinary quit ran during closing barrier");
                    failDepartureCancel=sendFails;cancel.Cancel();
                    Check(!PressSaveExit() && ordinaryExits==0 && RoomDeparture.Notifying,"ordinary exit raced notification cancellation");
                    Step();Fails<OperationCanceledException>(()=>blocked.GetAwaiter().GetResult());failDepartureCancel=false;
                    Check(!RoomDeparture.Notifying && ordinaryExits==0 && sentDeparture.Last().Frame.Operation=="room-stay" && failedDepartureSends==(sendFails?1:0),"missing receipt permitted host exit or failure was not injected");
                    if(!sendFails)Packet(client,1,sentDeparture.Single(x=>x.Target==2 && x.Frame.Operation=="room-stay").Frame);
                    else Check(!sentDeparture.Any(x=>x.Target==2 && x.Frame.Operation=="room-stay"),"failed revoke reached first guest");
                    Packet(host,3,armed);Packet(client,1,f);Packet(client,1,closing);
                    Check((Loss(NetError.Quit)!=null)==sendFails && !RoomDeparture.Notifying,"late receipt resurrected host delivery or fixture revoked the wrong guest");
                    Check(RoomDeparture.OrdinaryExitWaitSeconds==32,"exit quarantine not tied to display ACKs plus 30s notice and 2s margin");
                    for(var retry=0;retry<3;retry++)Check(!PressSaveExit() && ordinarySaves==0 && ordinaryExits==0 && ordinaryOffer==null && actualExit==null && !SaveExitGuard.Busy &&
                        ordinaryExitNotice?.Contains("32 秒")==true && RoomDeparture.OrdinaryExitWaitSeconds==32,"ordinary retry escaped or extended revocation quarantine");
                    AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[GameBuild.Host()]);
                    Check(RoomDeparture.OrdinaryExitWaitSeconds==0,"old service quarantine leaked to another host");
                    AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[host]);
                    departureTime=closingAt+29999;Packet(client,1,f);Packet(client,1,closing);Packet(host,3,armed);
                    Check(!PressSaveExit() && ordinarySaves==0 && ordinaryExits==0 && (Loss(NetError.Quit)!=null)==sendFails,"replay or early ordinary quit crossed live notice");
                    departureTime=closingAt+30000;
                    Check((SlowerClientQuit()!=null)==sendFails && RoomDeparture.OrdinaryExitWaitSeconds==2 && !PressSaveExit() && ordinaryExits==0,"clock margin did not protect still-armed guest");
                    departureTime=closingAt+31999;
                    Check(RoomDeparture.OrdinaryExitWaitSeconds==1 && !PressSaveExit() && ordinaryExits==0,"quarantine ended before safety margin");
                    departureTime=closingAt+32000;Packet(client,1,f);Packet(client,1,closing);Packet(host,3,armed);
                    Check(RoomDeparture.OrdinaryExitWaitSeconds==0 && host.NetHost!.ConnectedPeerIds.ToHashSet().SetEquals([2UL,3UL]) &&
                        ReferenceEquals(online,AdmissionTransport.OnlineGuest(2)),"deadline extended or first guest was disconnected to pass test");
                    Check(!PressSaveExit() && ordinarySaves==1 && ordinaryExits==1 && actualExit==NetError.Quit && ordinaryOffer==null && !SaveExitGuard.Busy,
                        "ordinary retry after bounded expiry was blocked or offered rebuild/restart");
                    Console.WriteLine($"PASS bounded ordinary Quit: restart={restart}, room-stay send-failed={sendFails}, guest 2 online/armed and second closing ACK withheld; 3.5s delayed display, retries/replays, 30s+2s margin, 1s slower client, no false return entry at 32s");
                    ordinaryReturn=null;
                }
                Console.WriteLine("PASS pause save-and-quit serialized with both restart/rebuild: missing closing receipt never exits; cancelled and failed-revoke paths bounded; late receipts ignored; all-receipts controls retained");
                using(var cancel=new CancellationTokenSource()){
                    var abort=RoomDeparture.Notify(host,false,cancel.Token);cancel.Cancel();Step();Fails<OperationCanceledException>(()=>abort.GetAwaiter().GetResult());
                    Check(sentDeparture.Last().Frame.Operation=="room-stay","did not revoke notice on cancel");
                }
                var missing=RoomDeparture.Notify(host,false,default);departureTime+=4050;Step();Fails<IOException>(()=>missing.GetAwaiter().GetResult());
                Check(sentDeparture.Last().Frame.Operation=="room-stay","missing guest did not abort safely");
                var changed=RoomDeparture.Notify(host,true,default);AdmissionTransport.Register(new SlotReservations().Reserve(8999,2,"replacement",[1]),AdmissionTransport.OnlineGuest(2)!.Peer);Step();
                Fails<IOException>(()=>changed.GetAwaiter().GetResult());var stale=sentDeparture.Last().Frame;
                var swapped=RoomDeparture.Notify(host,true,default);AdmissionTransport.Reset();Step();Fails<IOException>(()=>swapped.GetAwaiter().GetResult());Packet(client,1,stale);Check(Loss(NetError.Timeout)==null && RoomDeparture.OrdinaryExitWaitSeconds==0,"late event or exit quarantine crossed rooms");
                Console.WriteLine("PASS reliable encoded notices and 2-phase receipts (2 guests), restart vs rebuild vs ordinary quit/loss, 4s timeout never leaves, stale epoch/room/sender/slot and replay ignored");
            }finally{
                ordinaryReturn=null;departureTime=null;failDepartureCancel=false;OrdinaryExitHarness(false);
                foreach(var (t,m,_) in patches)Hooks.Unpatch(AccessTools.Method(t,m),HarmonyPatchType.Prefix,Hooks.Id);
                ClientReturn.NewSession();AdmissionTransport.Reset();AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[false]);
                AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[null]);AccessTools.PropertySetter(typeof(LanSession),"ClientService").Invoke(null,[null]);
            }
        });
    }
}
