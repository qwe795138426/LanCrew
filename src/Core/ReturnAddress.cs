namespace Sts2LanCoop.Core;

// Local navigation hint, not an admission credential. Never persisted or sent to a peer.
internal sealed record JoinedSeat(Endpoint Endpoint, string Adventure, string Session, ulong Slot, ulong Person, string Scope)
{
    internal bool Local(ulong person,string scope) => person==Person && scope==Scope;
    internal bool SameAdventure(Endpoint endpoint,AdmissionMessage room) => endpoint==Endpoint &&
        Guid.TryParseExact(Adventure,"N",out _) && Adventure==room.Adventure;
}
internal enum Departure { Interrupted, Rebuild, Restart }
internal sealed record ReturnAddress(JoinedSeat Seat, Departure Reason, string? NextRoom)
{
    internal string? Diagnostic {get;init;}
    internal string Message => Reason switch {
        Departure.Rebuild=>"房主准备重建续玩大厅。请手动重新加入并确认角色。",
        Departure.Restart=>"房主准备重开选角大厅。请手动重新加入并选择角色。",
        _=>(Diagnostic is {Length:>0}?Diagnostic+"\n":"")+"队伍连接已中断。房主开放大厅后，可手动返回原房间。"
    };
    internal void RequireTarget(Endpoint endpoint, AdmissionMessage room, ulong person, string scope)
    {
        if (!Seat.Local(person,scope) || endpoint!=Seat.Endpoint || !Guid.TryParseExact(room.Session,"N",out _) || !Guid.TryParseExact(room.Adventure,"N",out _) ||
            (Reason!=Departure.Interrupted && room.Session!=NextRoom) || (Reason==Departure.Rebuild && !room.Resume) ||
            (Reason==Departure.Restart ? room.Resume || room.Adventure==Seat.Adventure : !Seat.SameAdventure(endpoint,room)))
            throw new InvalidOperationException("原房间尚未就绪，或已更换对局。可重试；若要加入其他房间，请返回加入页重新选择。");
        if(room.Running)throw new InvalidOperationException("原房间仍在对局中，请等房主开放大厅后手动重试。");
    }
}
