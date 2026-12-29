namespace Sts2LanCoop.Core;

internal enum NetworkPhase { Waiting, Healthy, Transient, Persistent, Recovering, Silent, Stale, Disconnected }
[Flags] internal enum NetworkIssue { None=0, Delay=1, Jitter=2, Loss=4 }
internal readonly record struct NetworkView(LinkQuality Quality,NetworkPhase Phase,NetworkIssue Issue)
{
    internal int Priority=>Phase switch { NetworkPhase.Disconnected=>8,NetworkPhase.Stale=>7,NetworkPhase.Silent=>6,
        NetworkPhase.Persistent=>5,NetworkPhase.Transient=>4,NetworkPhase.Recovering=>3,NetworkPhase.Waiting=>2,_=>1 };
    internal string Color=>Phase is NetworkPhase.Disconnected or NetworkPhase.Persistent?"ffac99":Phase==NetworkPhase.Healthy?"9de4ce":Phase==NetworkPhase.Waiting?"bdcbc7":"f3d397";
    internal string Symptom=>Issue.HasFlag(NetworkIssue.Loss)?"丢包估值升高":Issue.HasFlag(NetworkIssue.Delay)?"长延迟":Issue.HasFlag(NetworkIssue.Jitter)?"抖动":"波动";
    internal string Title=>Phase switch {
        NetworkPhase.Healthy=>$"{Quality.Rtt:0}ms · 流畅",
        NetworkPhase.Transient=>"短时"+Symptom,
        NetworkPhase.Persistent=>"持续"+Symptom,
        NetworkPhase.Recovering=>"恢复复核中",
        NetworkPhase.Silent=>"短时未响应",
        NetworkPhase.Stale=>"样本过期",
        NetworkPhase.Disconnected=>"已断开（原生）",
        _=>"待采样"
    };
    internal string Advice=>Phase switch {
        NetworkPhase.Transient or NetworkPhase.Silent=>"暂缓重复操作，等待后续心跳；不据此断线或重建。",
        NetworkPhase.Persistent=>"请先减少下载等占用，再核对双方网络；端到端样本不能定位具体链路。",
        NetworkPhase.Recovering=>"等待至少两次、间隔一秒的正常心跳复核；不代表游戏状态已同步。",
        NetworkPhase.Stale=>"已超过 8 秒无有效心跳，连接状态未知；等待原生处理，不按正常连接显示。",
        NetworkPhase.Disconnected=>"以原生断开为准；不要用迟到心跳认定恢复。",
        NetworkPhase.Waiting=>"等待有效心跳；丢包事件不算心跳。",
        _=>"仅为端到端心跳估值，不证明公网可达或游戏状态同步。"
    };
    internal string Detail=>Title+" · "+(Phase is NetworkPhase.Stale or NetworkPhase.Silent or NetworkPhase.Disconnected?"最后样本：":"")+Quality.Text+"\n"+Advice;
}

internal readonly record struct NetworkPoint(long At,double? Rtt,double? Loss);

// Advisory only: never disconnect, reconnect, extend a native timeout or authorize a rebuild.
// Fixed one-second buckets; no wall-clock timestamps, addresses or persistent storage.
internal sealed class NetworkHealth
{
    internal const int Capacity=60, BucketMs=1000, SilenceMs=3000, StaleMs=8000;
    private readonly NetworkPoint[] history=new NetworkPoint[Capacity];
    private int head,count,badSamples,goodSamples;
    private long firstEvent=-1,lastEvent=-1,lastBad=-1,badStart=-1,goodStart=-1;
    internal long LossAt {get;private set;}=-1; // Separate from Quality.At: only a valid heartbeat renews that clock.
    private NetworkPhase phase=NetworkPhase.Waiting;
    private NetworkIssue issue;
    internal LinkQuality Quality {get;private set;}
    internal int Count=>count;
    internal bool Disconnected=>phase==NetworkPhase.Disconnected;
    internal static NetworkIssue Issues(LinkQuality q)=>(q.Rtt>=120?NetworkIssue.Delay:0)|(q.Jitter>=15?NetworkIssue.Jitter:0)|(q.Loss>=.015?NetworkIssue.Loss:0);
    internal void Observe(double rtt,double loss,long now,bool heartbeat)
    {
        if(Disconnected || now<0 || now<lastEvent)return;
        bool validHeartbeat=heartbeat && rtt is >0 and <=60000;
        bool validLoss=loss is >=0 and <=1;
        if(!validHeartbeat && !validLoss)return;
        var before=View(now).Phase;
        // Preserve the supported 3s heartbeat cadence, but don't combine isolated
        // replies across another silence. Loss-only events never advance Quality.At.
        bool interrupted=Quality.Rtt.HasValue && now-Quality.At>SilenceMs;
        if(firstEvent<0)firstEvent=now;
        lastEvent=now;
        if(validLoss)LossAt=now;
        Quality=Quality.Observe(rtt,loss,now,validHeartbeat);
        Store(now,validHeartbeat?rtt:null,validLoss?loss:null);
        var problem=validHeartbeat?Issues(Quality):validLoss && loss>=.015?NetworkIssue.Loss:NetworkIssue.None;
        if(problem!=NetworkIssue.None){
            goodSamples=0;goodStart=-1;issue=problem;
            if(badStart<0 || before==NetworkPhase.Stale){badStart=now;badSamples=0;lastBad=-1;}
            if(lastBad<0 || now-lastBad>=BucketMs){badSamples++;lastBad=now;}
            phase=badSamples>=3 && now-badStart>=4000?NetworkPhase.Persistent:NetworkPhase.Transient;
        } else if(validHeartbeat){
            badStart=lastBad=-1;badSamples=0; // A normal receipt breaks a run of anomalies.
            if(phase==NetworkPhase.Healthy && before==NetworkPhase.Healthy || phase==NetworkPhase.Waiting && before==NetworkPhase.Waiting){phase=NetworkPhase.Healthy;return;}
            phase=NetworkPhase.Recovering;
            if(interrupted){goodSamples=0;goodStart=-1;}
            if(goodStart<0){goodStart=now;goodSamples=1;}
            else if(now-goodStart>=1000)goodSamples++;
            if(goodSamples>=2){phase=NetworkPhase.Healthy;issue=NetworkIssue.None;badStart=lastBad=-1;badSamples=goodSamples=0;goodStart=-1;}
        }
    }
    internal NetworkView View(long now)
    {
        var state=phase;
        if(!Disconnected){
            // No first heartbeat yet: age from the first observation, not the latest loss event.
            long age=now-(Quality.Rtt.HasValue?Quality.At:firstEvent);
            if(firstEvent>=0 && age>=StaleMs)state=NetworkPhase.Stale;
            else if(firstEvent>=0 && age>=SilenceMs)state=NetworkPhase.Silent;
            else if(!Quality.Rtt.HasValue && state==NetworkPhase.Healthy)state=NetworkPhase.Waiting;
        }
        return new(Quality,state,issue);
    }
    internal void Disconnect()=>phase=NetworkPhase.Disconnected;
    private void Store(long now,double? rtt,double? loss)
    {
        long bucket=now/BucketMs*BucketMs;
        if(count>0){
            int last=(head+count-1)%Capacity;
            if(history[last].At==bucket){
                var old=history[last];
                history[last]=new(bucket,rtt.HasValue?Math.Max(old.Rtt??0,rtt.Value):old.Rtt,
                    loss.HasValue?Math.Max(old.Loss??0,loss.Value):old.Loss);return;
            }
        }
        if(count==Capacity){head=(head+1)%Capacity;count--;}
        history[(head+count++)%Capacity]=new(bucket,rtt,loss);
    }
    internal int CopyHistory(Span<NetworkPoint> target,long now)
    {
        int n=0;
        for(int i=0;i<count && n<target.Length;i++){
            var point=history[(head+i)%Capacity];
            if(point.At<=now && now-point.At<Capacity*BucketMs)target[n++]=point;
        }
        return n;
    }
}
