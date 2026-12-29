using System.Diagnostics;

namespace Sts2LanCoop.Core;

// Bounded aggregate observations, NOT a profiler or a cause classifier. The
// activity mask covers work begun/completed since the previous frame and work
// still active (including the read-ahead worker). No paths, IDs or user text.
internal static class FrameWork
{
    [Flags] internal enum Kind { Ui=1, Archive=2, ReadAhead=4, Resource=8 }
    internal readonly record struct Cost(long Calls,long Ticks,long PeakTicks,int Errors)
    {
        internal long PeakMs=>PeakTicks*1000/Stopwatch.Frequency;
        internal string Message=>$"{Calls}/{Ticks*1000/Stopwatch.Frequency}/{PeakMs}/{Errors}";
    }
    internal readonly record struct Snapshot(Cost Ui,Cost Archive,Cost ReadAhead,Cost Resource,int Text,int Ink,int Layout)
    {
        internal bool LongWork=>Ui.PeakMs>=34 || Archive.PeakMs>=34 || ReadAhead.PeakMs>=34 || Resource.PeakMs>=34;
        internal string Message=>$"modWork(count/totalMs/peakMs/recordedErrors) ui={Ui.Message} archive={Archive.Message} read={ReadAhead.Message} resource={Resource.Message} uiWrites(text/ink/layout)={Text}/{Ink}/{Layout} scope=mod-only overlap=interval-not-cause";
    }
    internal sealed class Counter
    {
        private readonly object sync=new();
        private long calls,ticks,peak;
        private int errors;
        internal int Active;
        internal void Record(long elapsed){lock(sync){calls++;ticks+=elapsed;peak=Math.Max(peak,elapsed);}}
        internal void Failed(){lock(sync)errors++;}
        internal Cost Drain(){lock(sync){var result=new Cost(calls,ticks,peak,errors);calls=ticks=peak=0;errors=0;return result;}}
    }
    internal readonly struct Scope : IDisposable
    {
        private readonly Counter counter;
        private readonly Kind kind;
        private readonly long start;
        internal Scope(Counter counter,Kind kind){
            this.counter=counter;this.kind=kind;start=Stopwatch.GetTimestamp();
            Interlocked.Increment(ref counter.Active);Interlocked.Or(ref activity,(int)kind);
        }
        public void Dispose(){
            counter.Record(Stopwatch.GetTimestamp()-start);
            Interlocked.Or(ref activity,(int)kind);Interlocked.Decrement(ref counter.Active);
        }
    }
    private static readonly Counter ui=new(),archive=new(),read=new(),resource=new();
    private static int activity,textWrites,inkWrites,layouts;
    private static Counter For(Kind kind)=>kind switch {
        Kind.Ui=>ui,Kind.Archive=>archive,Kind.ReadAhead=>read,Kind.Resource=>resource,
        _=>throw new ArgumentOutOfRangeException(nameof(kind))
    };
    internal static Scope Measure(Kind kind)=>new(For(kind),kind);
    internal static void Failed(Kind kind)=>For(kind).Failed();
    internal static void UiWrite(bool text=false,bool ink=false,bool layout=false){
        if(text)Interlocked.Increment(ref textWrites);
        if(ink)Interlocked.Increment(ref inkWrites);
        if(layout)Interlocked.Increment(ref layouts);
    }
    internal static Kind TakeActivity(){
        var result=(Kind)Interlocked.Exchange(ref activity,0);
        if(Volatile.Read(ref ui.Active)>0)result|=Kind.Ui;
        if(Volatile.Read(ref archive.Active)>0)result|=Kind.Archive;
        if(Volatile.Read(ref read.Active)>0)result|=Kind.ReadAhead;
        if(Volatile.Read(ref resource.Active)>0)result|=Kind.Resource;
        return result;
    }
    internal static Snapshot Drain()=>new(ui.Drain(),archive.Drain(),read.Drain(),resource.Drain(),
        Interlocked.Exchange(ref textWrites,0),Interlocked.Exchange(ref inkWrites,0),Interlocked.Exchange(ref layouts,0));
    internal static void ResetWindow(){_=Drain();_=TakeActivity();}

    // Main-thread hint, with a freshness limit. If the HUD stops sampling or is
    // detached, optional work cannot remain permanently suppressed.
    private static string? pressureRoom;
    private static long sampled;
    private static bool high;
    internal static void Publish(string? room,bool pressure,long now){pressureRoom=room;high=pressure;sampled=now;}
    internal static bool Deferred(long now)=>high && !string.IsNullOrEmpty(pressureRoom) && now>=sampled && now-sampled<=1000;
    internal static bool Deferred(string? room,long now)=>room==pressureRoom && Deferred(now);
}
