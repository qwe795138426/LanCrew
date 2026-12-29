using Godot;
using Sts2LanCoop.Core;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Sts2LanCoop.Mod;

// Main-thread only. Never spin through a backlog after a slow frame. Required
// role loads/polls outrank decorative icons; optional work still makes progress.
internal sealed class FrameJobs
{
    private readonly Queue<Action> pending = new(),required = new();
    private ulong? last;
    private long? optionalAt;
    internal int Count => pending.Count+required.Count;
    internal void Add(Action job,bool essential=false) => (essential?required:pending).Enqueue(job);
    internal bool Advance(ulong frame,long now=0,bool pressure=false)
    {
        if(frame==last)return false;
        bool demand=required.Count>0;
        if(!demand && pressure && optionalAt is {} at && now>=at && now-at<1000)return false;
        if(!(demand?required:pending).TryDequeue(out var job))return false;
        last=frame;if(!demand)optionalAt=now;
        using var work=FrameWork.Measure(FrameWork.Kind.Resource);
        job();return true;
    }
}

internal static class LobbyWarmup
{
    private static readonly FrameJobs Jobs = new();
    private static bool scheduled, rolesScheduled, rolesReady;
    private static PackedScene? roleCard;
    private static Exception? roleError;
    internal static Texture2D? Unknown { get; private set; }

    internal static void Start(SceneTree tree)
    {
        if (scheduled) return;
        scheduled = true;
        // Prioritize the five lobby buttons; history and HUD use the same cache.
        foreach (var name in new[]{"users","send","settings-2","play","archive","book-open","layers","star",
            "shield-check","history","bookmark","trash-2","chevron-up","chevron-down","signal","rotate-ccw","shuffle","save","refresh-cw"})
            Jobs.Add(()=>LanCrew.Plugin.WarmIcon(name));
        Pump(tree,"icons");
    }

    internal static void Roles(SceneTree tree)
    {
        if (rolesScheduled) return;
        rolesScheduled = true;
        int remaining=2;
        void Done(Exception? error){roleError??=error;if(--remaining==0)rolesReady=true;}
        QueueAsset<PackedScene>("res://scenes/ui/submenu_button.tscn",(asset,error)=>{roleCard=asset;Done(error);});
        QueueAsset<Texture2D>("res://images/ui/main_menu/submenu_unknown.png",(asset,error)=>{Unknown=asset;Done(error);});
        Pump(tree,"role assets");
    }

    private static void QueueAsset<T>(string path,Action<T?,Exception?> complete) where T:Resource
    {
        bool finished=false;
        void Finish(T? asset,Exception? error=null){
            if(finished)return;finished=true;
            if(error!=null){
                FrameWork.Failed(FrameWork.Kind.Resource);
                // One per failed asset, no resource paths or arbitrary engine text.
                GD.PushWarning("[LanCrew] Role warmup failed: "+error.GetType().Name);
            }
            complete(asset,error);
        }
        void Poll()
        {
            if(finished)return;
            T? asset;
            try
            {
                switch(ResourceLoader.LoadThreadedGetStatus(path))
                {
                    case ResourceLoader.ThreadLoadStatus.InProgress:Jobs.Add(Poll,true);return;
                    case ResourceLoader.ThreadLoadStatus.Loaded:
                        // Consume only after Loaded, exactly once per request.
                        asset=ResourceLoader.LoadThreadedGet(path) as T;break;
                    default:throw new InvalidOperationException("角色资源后台加载未完成。");
                }
                if(asset==null)throw new InvalidOperationException("角色资源类型不匹配。");
            }
            catch(Exception ex){Finish(null,ex);return;}
            Finish(asset); // Do not catch/re-enter a failing completion callback.
        }
        Jobs.Add(()=>{
            if(finished)return;
            try
            {
                var result=ResourceLoader.LoadThreadedRequest(path);
                if(result is not (Error.Ok or Error.Busy))throw new InvalidOperationException("角色资源请求未接受："+result);
            }
            catch(Exception ex){Finish(null,ex);return;}
            Jobs.Add(Poll,true);
        },true);
    }

    private static bool pumping;
    private static void Pump(SceneTree tree,string phase)
    {
        // Roles can be requested before Start. Previously Start installed a
        // second ProcessFrame handler in that order, despite the shared queue.
        if(pumping)return;
        pumping=true;
        double total=0,peak=0;
        int frames=0;
        void Tick()
        {
            var started=Stopwatch.GetTimestamp();
            bool ran=false;
            try {
                var now=System.Environment.TickCount64;
                ran=Jobs.Advance(Engine.GetProcessFrames(),now,FrameWork.Deferred(now));
            }
            catch(Exception ex){ran=true;FrameWork.Failed(FrameWork.Kind.Resource);GD.PushWarning($"[LanCrew] Lobby warmup: {ex.GetType().Name}");}
            if(ran){var ms=Stopwatch.GetElapsedTime(started).TotalMilliseconds;total+=ms;peak=Math.Max(peak,ms);frames++;}
            if(Jobs.Count!=0)return;
            tree.ProcessFrame-=Tick;pumping=false;
            GD.Print($"[LanCrew] Lobby warmup {phase}, frames={frames}, work={total:F2} ms, peak={peak:F2} ms");
        }
        tree.ProcessFrame+=Tick;
    }

    internal static async Task<PackedScene> Card(SceneTree tree,CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Roles(tree);
        while(!rolesReady){stop.ThrowIfCancellationRequested();await tree.ToSignal(tree,SceneTree.SignalName.ProcessFrame);}
        stop.ThrowIfCancellationRequested();
        return roleCard??throw new InvalidOperationException("未能加载角色选择卡，请检查游戏文件后重启。",roleError);
    }
}
