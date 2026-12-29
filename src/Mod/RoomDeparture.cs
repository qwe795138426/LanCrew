using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// A notification barrier, never a connection request or reservation. The host may
// leave only after the current connected guests have displayed this specific notice.
internal static class RoomDeparture
{
    private const string Rebuild="room-rebuild", Restart="room-restart", Ack="room-notified", Closing="room-leaving", Armed="room-confirmed", Cancel="room-stay";
    private static int sequence, latest;
    private const int NoticeLifetime=30000, ExitSafetyMargin=2000;
    private static Delivery? sending, revoked;
    // A canceled preview may already be gone while its notification is still unwinding.
    internal static bool Notifying=>sending!=null;
    internal static int OrdinaryExitWaitSeconds=>revoked?.ExitWaitSeconds??0;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static long Now()=>System.Environment.TickCount64;
    private static ReloadFrame? received;
    private static long receivedUntil;
    private static bool closing;
    internal static bool Unexpected(NetErrorInfo error)=>!error.SelfInitiated &&
        error.GetReason() is NetError.Timeout or NetError.UnknownNetworkError or NetError.NoInternet;

    internal sealed class Delivery(NetHostGameService host, ReloadFrame frame, Dictionary<ulong,AdmissionTransport.Guest> guests) : IDisposable
    {
        private readonly HashSet<ulong> replies=[];
        private bool confirming;
        private long quitAfter;
        internal int ExitWaitSeconds=>ReferenceEquals(host,LanSession.HostedService) && frame.Session==AdmissionTransport.Session
            ? (int)Math.Max(0,(quitAfter-Now()+999)/1000) : 0;
        internal string NextRoom=>frame.Request;
        internal bool Current => ReferenceEquals(host,LanSession.HostedService) && frame.Session==AdmissionTransport.Session && frame.Epoch==QuickReload.Epoch &&
            host.NetHost is {} net && net.ConnectedPeerIds.ToHashSet().SetEquals(guests.Keys) && guests.All(p=>ReferenceEquals(p.Value,AdmissionTransport.OnlineGuest(p.Key)));
        internal bool Delivered=>confirming && Current && guests.Keys.All(replies.Contains);
        internal void Accept(INetGameService service,ulong sender,ReloadFrame reply){
            if(ReferenceEquals(service,host) && Current && reply.Request==frame.Request && reply.Index==frame.Index && reply.Operation==(confirming?Armed:Ack) && guests.ContainsKey(sender))replies.Add(sender);
        }
        internal async Task Deliver(bool commit,CancellationToken stop){
            confirming=commit;replies.Clear();stop.ThrowIfCancellationRequested();
            var start=Now();
            // Every guest has already ACKed display before this phase, so its 30s
            // notice expires no later than this deadline (+ clock/scheduling margin).
            // Set before sending: even a partial Closing send can arm a guest.
            if(commit && guests.Count!=0)quitAfter=start+NoticeLifetime+ExitSafetyMargin;
            foreach(var id in guests.Keys)QuickReload.Send(host,id,commit ? frame with{Operation=Closing} : frame);
            while(true){
                if(!Current)throw new IOException("通知期间队伍已变化，未退出本局。");
                if(Now()-start>=4000)throw new IOException("有在线队友未收到通知，本局未退出。请核对连接后重试。");
                if(guests.Keys.All(replies.Contains))return;
                await NextFrame();stop.ThrowIfCancellationRequested();
            }
        }
        public void Dispose(){
            if(!ReferenceEquals(sending,this))return;
            sending=null;
            if(!ReferenceEquals(host,LanSession.HostedService) || frame.Session!=AdmissionTransport.Session || host.NetHost is not {} net)return;
            // Sending Cancel is not proof of receipt. Until the original notices
            // expire, an ordinary Quit could still look like a rebuild/restart.
            // Neither repeated exit clicks nor failed revocation extend this bound.
            if(quitAfter!=0)revoked=this;
            foreach(var id in net.ConnectedPeerIds.ToArray())
                if(guests.TryGetValue(id,out var guest) && ReferenceEquals(guest,AdmissionTransport.OnlineGuest(id)))try { QuickReload.Send(host,id,frame with{Operation=Cancel}); } catch(Exception ex){AdmissionTransport.Warn(ex);}
        }
    }

    internal static async Task<Delivery> Notify(INetHostGameService expected,bool restart, CancellationToken stop)
    {
        if(sending!=null || LanSession.HostedService is not {} host || !ReferenceEquals(host,expected) || host.NetHost==null)
            throw new InvalidOperationException("原房间已关闭，未发起重建。");
        var guests=host.NetHost.ConnectedPeerIds.ToDictionary(id=>id,id=>AdmissionTransport.OnlineGuest(id)??throw new IOException("队友身份已变化，请重新操作。"));
        var frame=new ReloadFrame{Operation=restart?Restart:Rebuild,Session=AdmissionTransport.Session,Epoch=QuickReload.Epoch,
            Request=Guid.NewGuid().ToString("N"),Index=checked(++sequence)};
        var op=sending=new Delivery(host,frame,guests);
        try {
            await op.Deliver(false,stop); // ACK after UI mount, then confirm actual intent to close.
            await op.Deliver(true,stop);
            return op;
        } catch {op.Dispose();throw;}
    }
    private static async Task NextFrame(){var tree=NGame.Instance!.GetTree();await tree.ToSignal(tree,SceneTree.SignalName.ProcessFrame);}

    internal static bool Receive(INetGameService service,ulong sender,ReloadFrame frame)
    {
        if(frame.Operation is not (Rebuild or Restart or Ack or Armed or Closing or Cancel))return false;
        if(!LanSession.Active || frame.Session!=AdmissionTransport.Session || frame.Epoch!=QuickReload.Epoch || frame.Index<=0 ||
            !Guid.TryParseExact(frame.Request,"N",out _) || frame.Request==frame.Session)return true;
        if(frame.Operation is Ack or Armed){sending?.Accept(service,sender,frame);return true;}
        if(sender!=1 || !ReferenceEquals(LanSession.ClientService,service) || frame.Index<latest)return true;
        if(frame.Operation==Cancel){
            if(frame.Index==latest && received!=null && received.Request!=frame.Request)return true;
            latest=frame.Index;received=null;closing=false;ClientReturn.HideNotice();return true;
        }
        if(frame.Operation==Closing){
            if(frame.Index==latest && received?.Request==frame.Request && received.Epoch==frame.Epoch && Now()<receivedUntil){
                closing=true;QuickReload.Send(service,1,frame with{Operation=Armed});
            }
            return true;
        }
        if(frame.Index==latest && (received?.Request!=frame.Request || received.Operation!=frame.Operation))return true;
        if(frame.Index!=latest){
            ClientReturn.ShowNotice(frame.Operation==Restart?Departure.Restart:Departure.Rebuild);
            latest=frame.Index;received=frame;closing=false;receivedUntil=Now()+NoticeLifetime;
        }
        QuickReload.Send(service,1,frame with{Operation=Ack});return true;
    }
    internal static ReturnAddress? OnDisconnect(JoinedSeat seat,NetErrorInfo error)
    {
        if(seat.Session!=AdmissionTransport.Session || !ReferenceEquals(ClientReturn.LastSeat,seat) || error.SelfInitiated)return null;
        if(Unexpected(error))return new(seat,Departure.Interrupted,null);
        if(error.GetReason()!=NetError.Quit || !closing || received is not {} notice || notice.Session!=seat.Session ||
            notice.Epoch!=QuickReload.Epoch || Now()>=receivedUntil)return null;
        return new(seat,notice.Operation==Restart?Departure.Restart:Departure.Rebuild,notice.Request);
    }
    internal static void Reset(){sending=revoked=null;received=null;sequence=latest=0;receivedUntil=0;closing=false;ClientReturn.HideNotice();}
}
