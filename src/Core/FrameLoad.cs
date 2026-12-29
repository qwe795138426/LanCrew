namespace Sts2LanCoop.Core;

// Main thread, one value per LAN HUD. No queue or catch-up after a stall.
internal struct FrameLoad
{
    internal const int BurstMs=100, CooldownMs=2000, CaptionIntervalMs=1500;
    internal readonly record struct Report(int Frames,int Slow,long PeakMs,int Changes,int Bursts,long HighMs,
        int UiNear,int ArchiveNear,int ReadNear,int ResourceNear)
    {
        internal string Message => $"[LanCrew Frame] frames={Frames} slow34ms={Slow} peakMs={PeakMs} switches={Changes} bursts100ms={Bursts} reducedMs={HighMs} nearSlow(ui/archive/read/resource)={UiNear}/{ArchiveNear}/{ReadNear}/{ResourceNear}";
    }
    private string? room;
    private long last,start,peak,holdUntil,highMs;
    private int frames,slow,changes,block,bad,quietBlocks,bursts,uiNear,archiveNear,readNear,resourceNear;
    internal bool High {get;private set;}
    internal readonly int Samples=>frames;

    internal Report? Sample(string? activeRoom,long now,FrameWork.Kind work=0)
    {
        if(string.IsNullOrEmpty(activeRoom) || room!=activeRoom || now<last){
            this=default;
            if(!string.IsNullOrEmpty(activeRoom)){room=activeRoom;start=last=now;}
            return null;
        }
        long delta=now-last;last=now;
        frames++;peak=Math.Max(peak,delta);
        if(High)highMs+=delta;
        if(delta>=34){
            slow++;bad++;
            if((work&FrameWork.Kind.Ui)!=0)uiNear++;
            if((work&FrameWork.Kind.Archive)!=0)archiveNear++;
            if((work&FrameWork.Kind.ReadAhead)!=0)readNear++;
            if((work&FrameWork.Kind.Resource)!=0)resourceNear++;
        }
        bool next=High;
        if(delta>=BurstMs){bursts++;holdUntil=now+CooldownMs;quietBlocks=0;next=true;}
        // Sustained pressure still uses 6/20 entry. Two <=2/20 blocks and the
        // finite burst hold must both pass before recovery; 3..5 keeps the state.
        if(++block==20){
            quietBlocks=bad<=2?Math.Min(quietBlocks+1,2):0;
            if(bad>=6)next=true;
            block=bad=0;
        }
        if(next && now>=holdUntil && quietBlocks>=2)next=false;
        if(next!=High){High=next;changes++;}
        if(now-start<30000 || frames<20)return null;
        var report=new Report(frames,slow,peak,changes,bursts,highMs,uiNear,archiveNear,readNear,resourceNear);
        frames=slow=changes=bursts=uiNear=archiveNear=readNear=resourceNear=0;peak=highMs=0;start=now;
        return report; // Includes quiet windows so associated work counters are drained too.
    }

    // Compare displayed meaning, not heartbeat timestamps, loss estimates or
    // jitter that do not appear in the collapsed caption. No strings allocated.
    private readonly record struct CaptionKey(NetworkPhase Phase,NetworkIssue Issue,double? Rtt,int Unread)
    {
        internal static CaptionKey From(NetworkView? view,int unread){
            var phase=view?.Phase??NetworkPhase.Waiting;
            return new(phase,phase is NetworkPhase.Transient or NetworkPhase.Persistent?view!.Value.Issue:0,
                phase==NetworkPhase.Healthy && view?.Quality.Rtt is {} rtt?Math.Round(rtt,MidpointRounding.AwayFromZero):null,unread);
        }
        internal bool SameState(CaptionKey other)=>Phase==other.Phase && Issue==other.Issue && Unread==other.Unread;
    }
    private CaptionKey? previous;
    private long painted;
    internal void InvalidateCaption()=>previous=null;
    internal bool CaptionDue(string? activeRoom,long now,NetworkView? view,int unread)
    {
        if(room!=activeRoom){this=default;room=activeRoom;start=last=now;}
        var key=CaptionKey.From(view,unread);
        if(previous is {} before){
            if(before==key)return false;
            // Only changing RTT numerals may wait. State, symptoms and unread
            // always pass on the unchanged 500 ms HUD tick, even during cooldown.
            if(High && before.SameState(key) && now>=painted && now-painted<CaptionIntervalMs)return false;
        }
        previous=key;painted=now;
        return true;
    }
}

// Main-thread idle prefetch only. Explicit save/SL/restore reads never use this
// gate. A new room gets one attempt; ongoing pressure cannot starve it forever.
internal struct IdleWorkGate
{
    private string? room;
    private long attempted;
    internal bool Due(string? activeRoom,long now,bool pressure)
    {
        if(string.IsNullOrEmpty(activeRoom)){this=default;return false;}
        if(room==activeRoom && now>=attempted && now-attempted<(pressure?5000:1000))return false;
        room=activeRoom;attempted=now;return true;
    }
}

// A single decision shared by production and the headless HUD fixture.
internal struct HudCaptionPaint
{
    private string? text,ink;
    internal HudCaptionPaint(string text,string ink){this.text=text;this.ink=ink;}
    internal (bool Text,bool Ink) Change(string caption,string color){
        var changed=(caption!=text,color!=ink);text=caption;ink=color;return changed;
    }
}
