using System.Diagnostics;

namespace Sts2LanCoop.Core;

// Bound the work *between* native service calls. A single callback cannot be preempted.
internal struct ReceiveBudget
{
    internal const int Events = 64, Bytes = 256 * 1024;
    internal static readonly long Ticks = Stopwatch.Frequency / 500;
    private ulong _frame;
    private long _started, _used, _previousFrame;
    private int _events, _bytes, _ramp;
    private bool _polled, _begun;
    internal readonly bool Recovering=>_ramp is >0 and <4;
    internal readonly int EventLimit=>Recovering?_ramp*(Events/4):Events;
    internal readonly int ByteLimit=>Recovering?_ramp*(Bytes/4):Bytes;
    internal readonly long TimeLimit=>Recovering?_ramp*(Ticks/4):Ticks;
    // One nonblocking ENet service opportunity per transport frame, even after preemption.
    // Count a poll even when the socket is empty; never bypass byte/event caps.
    internal bool TryHostPoll(long now)
    {
        if (_events >= EventLimit || _bytes >= ByteLimit || (_polled && !Available(now))) return false;
        _polled=true;
        return true;
    }
    internal void Begin(ulong frame, long now)
    {
        if (!_begun || _frame != frame) {
            // Add only a recovery envelope to the existing 0.8.4 hard budget.
            // Native backlog stays in ENet; no replay queue, reordering or extra credit.
            if(_begun && now-_previousFrame>=Stopwatch.Frequency/10)_ramp=1;
            else if(Recovering)_ramp++;
            _previousFrame=now;_begun=true;
            _frame=frame; _polled=false; _events=_bytes=0; _used=0;
        }
        _started=now;
    }
    internal readonly bool Available(long now) => _events < EventLimit && _bytes < ByteLimit && _used+now-_started < TimeLimit;
    internal void Count(int bytes) { _events++; _bytes+=Math.Min(bytes, Bytes); }
    internal void Pause(long now) => _used+=now-_started;
}

internal sealed class FlushGate
{
    private ulong? frame;
    private ulong serial;
    private bool pending;
    internal bool Schedule(ulong current,out ulong ticket){
        ticket=0;
        if(pending || frame==current)return false;
        frame=current;pending=true;ticket=++serial;return true;
    }
    internal bool Take(ulong ticket){
        if(!pending || ticket!=serial)return false;
        pending=false;return true;
    }
    internal void Reset(){pending=false;frame=null;}
}

internal struct HostPollWindow
{
    private long _last, _until, _maxGap;
    private int _late, _calls, _limited;
    internal string? Record(long now,bool limited)
    {
        if(_until!=0){
            var gap=now-_last;
            if(gap>=100)_late++;
            _maxGap=Math.Max(_maxGap,gap);
        }else if(_until==0)_until=now+10000;
        _last=now;_calls++;if(limited)_limited++;
        if(now<_until)return null;
        string? report=_late==0&&_limited==0?null:
            $"[LanCrew] Host poll: calls={_calls}, maxGapMs={_maxGap}, gaps100ms={_late}, budgetHits={_limited}";
        _until=now+10000;_calls=0;_late=_limited=0;_maxGap=0;
        return report;
    }
}

// Only the newly connected peer can spend a grant. Separate info and sync
// connections cannot send application traffic to the game before admission.
internal sealed class AdmissionPeers<T> where T:notnull
{
    private readonly Dictionary<T,(long Last,ulong Slot)> _peers=[];
    private long _sweep;
    internal int Count=>_peers.Count;
    internal bool Connect(T peer,long now) => _peers.Count < 12 && _peers.TryAdd(peer,(now,0));
    internal ulong SlotOf(T peer) => _peers.TryGetValue(peer,out var state)?state.Slot:0;
    internal bool Active(T peer) => SlotOf(peer)!=0;
    internal bool Pending(T peer,long now,bool touch=false)
    {
        if (!_peers.TryGetValue(peer,out var state) || state.Slot!=0 || now-state.Last>=15000) return false;
        if(touch) _peers[peer]=(now,0);
        return true;
    }
    internal void Admit(T peer,ulong slot,long now)
    {
        if(slot<=1 || !Pending(peer,now)) throw new InvalidDataException("未登记或预留已超时。");
        foreach(var item in _peers) if(item.Value.Slot==slot)throw new InvalidDataException("角色已连接。");
        _peers[peer]=(now,slot);
    }
    internal ulong Remove(T peer) => _peers.Remove(peer,out var state) ? state.Slot : 0;
    internal void Clear(){_peers.Clear();_sweep=0;}
    internal void Sweep(long now,Predicate<T> dead,Action<T> close)
    {
        if(now<_sweep)return;
        _sweep=now+250;
        foreach(var (peer,state) in _peers)
            if((state.Slot==0 && now-state.Last>=15000) || dead(peer)){
                _peers.Remove(peer);close(peer);
            }
    }
}

internal readonly record struct LinkQuality(double? Rtt,double? Jitter,double? Loss,long At)
{
    internal LinkQuality Observe(double rtt,double loss,long now,bool heartbeat=true)
    {
        double? validLoss=loss is >=0 and <=1 ? loss : null;
        var previous=Fresh(now)?this:default;
        if(!heartbeat || rtt is not (>0 and <=60000))
            return new(Rtt,Jitter,validLoss,At);
        double? jitter=null;
        if(previous.Rtt is double last){
            var delta=Math.Abs(rtt-last);
            jitter=previous.Jitter is double old ? old*.75+delta*.25 : delta;
        }
        return new(rtt,jitter,validLoss,now);
    }
    internal bool Fresh(long now)=>Rtt.HasValue && now-At is >=0 and <8000;
    internal int Pace(long now)
    {
        if(!Fresh(now))return 2;
        if(Loss>=.05 || Jitter>=40 || Rtt>=250)return 1;
        if(Loss==null || Jitter==null || Loss>=.015 || Jitter>=15 || Rtt>=120)return 2;
        return Rtt<55 && Jitter<6 && Loss<.005?6:4;
    }
    private static string Ms(double? value)=>value is double n?$"≈{n:0} ms":"暂无";
    internal string Text => $"延迟 {Ms(Rtt)}   抖动 {Ms(Jitter)}   丢包 {(Loss.HasValue?$"≈{Loss:P1}":"暂无")}";
}

internal sealed class TransferPacer
{
    private int _limit=2, _stable;
    // React immediately to a degraded link. Ramp up over several frames.
    internal int Next(int slowest,int peers)
    {
        int goal=Math.Min(slowest, Math.Max(1,12/Math.Max(1,peers)));
        if(goal<=_limit){_stable=0;_limit=goal;}
        else if(++_stable>=4){_stable=0;_limit++;}
        return _limit;
    }
    internal static ulong Window(int bytes) => 30000UL + (ulong)((bytes+ReloadWire.ChunkSize-1)/ReloadWire.ChunkSize)*100UL;
}

internal static class TunnelDiagnostics
{
    internal static string Describe(ushort local,string? external,ushort? bound,int connects,int received,
        NetworkView? sample=null,int budgetHits=0,int rejected=0)
    {
        var lines=new List<string>();
        if(bound.HasValue && bound!=local)lines.Add($"监听端口不符，配置 UDP {local}，实际 UDP {bound}。请核对转发目标。");
        else lines.Add(bound.HasValue?$"已监听本机 UDP {bound}。":$"配置本机 UDP {local}，监听状态未知。");
        if(string.IsNullOrWhiteSpace(external))lines.Add("未配置公网邀请；局域网使用不需要 FRP。");
        else if(!external.Contains(':') || !Endpoint.TryParse(external,out var ep,out _))lines.Add("公网邀请无效，请填入域名或 IPv4 和外部端口。");
        else lines.Add($"FRP 应转发 UDP {ep!.Port} → 本机 {local}；外部端口可与本机端口不同，请人工核对 UDP 类型、目标端口与防火墙。");
        lines.Add(connects==0?"本房累计尚无连接；不能仅据此判断隧道故障。":received>0?
            "本房累计已有收包，来源可能是局域网，不代表当前仍在线。":"本房累计已有连接，尚未收到数据。");
        lines.Add(sample is {} view?(view.Quality.Rtt.HasValue?"最近心跳样本（可能过期）：":"暂无有效心跳；丢包事件不代表响应：")+view.Detail:"暂无有效心跳，无法判断端到端质量。");
        if(budgetHits>0 || rejected>0)lines.Add($"本房收包预算触发 {budgetHits} 次，异常 {rejected} 次；是本机处理计数，不是链路丢包率。");
        lines.Add("仅依据配置和已有网络样本；未读取 FRP 配置、未探测外部主机，公网可达性未验证。端到端波动不能归因于 FRP 或某一段链路。");
        return string.Join("\n",lines);
    }
}
