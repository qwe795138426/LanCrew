namespace Sts2LanCoop.Core;

internal readonly record struct BackgroundEngineState(int MaxFps,bool LowProcessor,int SleepUsec=0);

// A compare-and-restore lease, not a preference. A competing runtime writer wins
// until the next focus cycle; never continuously fight another limiter/mod.
internal struct BackgroundPollLease
{
    internal const int CeilingFps=30;
    internal static bool Required(bool enabled,bool desktop,bool focused,bool paused,bool currentHost)=>
        enabled && desktop && !focused && !paused && currentHost;
    private BackgroundEngineState saved,applied;
    internal bool Held {get;private set;}
    internal bool Yielded {get;private set;}
    internal readonly int OriginalSleep=>saved.SleepUsec;
    internal readonly int BorrowedSleep=>applied.SleepUsec;
    internal BackgroundEngineState Step(bool required,BackgroundEngineState current)
    {
        if(!required){current=Release(current);Yielded=false;return current;}
        if(Held && current!=applied){current=Release(current);Yielded=true;}
        if(Held || Yielded)return current;
        saved=current;
        // Preserve a deliberate stricter cap. Zero means unlimited in Godot.
        int cap=current.MaxFps>0?Math.Min(current.MaxFps,CeilingFps):CeilingFps;
        // Godot also applies the idle sleep when it cannot draw, independently of
        // LowProcessorUsageMode. Never shorten a deliberately lower FPS cap.
        applied=new(cap,false,Math.Min(current.SleepUsec,1_000_000/cap));
        Held=true;
        return applied;
    }
    private BackgroundEngineState Release(BackgroundEngineState current)
    {
        if(!Held)return current;
        Held=false;
        return new(current.MaxFps==applied.MaxFps?saved.MaxFps:current.MaxFps,
            current.LowProcessor==applied.LowProcessor?saved.LowProcessor:current.LowProcessor,
            current.SleepUsec==applied.SleepUsec?saved.SleepUsec:current.SleepUsec);
    }
}

// An early owner-thread opportunity, not a catch-up timer. Several callbacks for
// one render frame cannot mint more service opportunities after a long frame.
internal struct EarlyTransportGate
{
    private ulong? frame;
    private bool busy;
    internal readonly bool Used(ulong current)=>frame==current;
    internal bool Enter(ulong current)
    {
        if(busy || Used(current))return false;
        frame=current;busy=true;return true;
    }
    internal void Exit()=>busy=false;
}
