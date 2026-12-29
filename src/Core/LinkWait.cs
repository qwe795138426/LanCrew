namespace Sts2LanCoop.Core;

internal enum WaitReason { None, Silence, Loading, Loss, Checking, Team }

// UI admission only: never mark a peer disconnected/ready or mutate the native action queue.
internal sealed class LinkWait
{
    internal const int TimeoutMs=60000;
    private ulong? first, last, severeSince, recovery;
    private ulong recheckUntil;
    private bool rechecked, severeConfirmed;
    internal WaitReason Reason {get;private set;}
    internal ulong SilenceMs {get;private set;}
    private double mean,variance;
    private int samples;
    // Only trustworthy fresh replies affect the UI grace. Never alter ENet or SL deadlines.
    internal ulong GraceMs => samples<4 ? 3000UL : (ulong)Math.Clamp(1800+3*mean+4*variance,3000,6500);
    private void Learn(double rtt){
        if(rtt is not (>0 and <=4000))return;
        if(samples==0)mean=rtt;
        else{variance=.75*variance+.25*Math.Abs(rtt-mean);mean=.875*mean+.125*rtt;}
        if(samples<4)samples++;
    }
    internal bool Waiting {get;private set;}
    // A replacement statistics object is not evidence of reconnection. Keep only
    // the wait latch within the same HUD/service, never the old samples or clock.
    internal LinkWait Replacement()=>new(){Waiting=Waiting};
    internal bool Step(ulong now, ulong? receipt, bool loading, double loss, bool localStall=false,double rtt=0)
    {
        first??=now;
        bool fresh=receipt is {} stamp && stamp<=now && (!last.HasValue || stamp>last.Value);
        if(fresh){
            last=receipt;
            // A newer timestamp can already be stale after a long frame. Keep it
            // for the silence clock, but only a recent reply restores catch-up.
            if(now-receipt!.Value<1500){
                rechecked=false;
                if(!localStall && !loading && !Waiting && loss is >=0 and <.4)Learn(rtt);
            }
        }
        if(localStall){
            // Do not credit the local scheduling gap to a remote peer. Grant just one
            // catch-up interval until another heartbeat arrives, even on repeated stalls.
            recovery=null;severeSince=null;severeConfirmed=false;
            if(!Waiting && !rechecked){recheckUntil=now+1000;rechecked=true;}
        }
        if(now<recheckUntil && !Waiting)return false;
        ulong age=now-Math.Min(now,last??first.Value);
        SilenceMs=age;
        // The HUD polls every 500 ms; reading one cached loss estimate six times
        // is not six observations. Silence remains independently time-bounded.
        if(!loading && loss is >=.6 and <=1){
            if(severeSince==null)severeSince=now;
            else if(fresh && last>severeSince)severeConfirmed=true;
        }else{severeSince=null;severeConfirmed=false;}
        bool silent=age>=(loading?8000UL:GraceMs);
        if(silent || severeConfirmed && severeSince is {} start && now-start>=3000){
            Waiting=true;recovery=null;
        }
        Reason=!Waiting?WaitReason.None:silent?(loading?WaitReason.Loading:WaitReason.Silence):
            loss is >=.4 and <=1?WaitReason.Loss:WaitReason.Checking;
        if(!Waiting)return false;
        if(age>=1500 || loss is not (>=0 and <.4) || (recovery is {} previous && now-previous>2500))recovery=null;
        else if(fresh){
            recovery??=last;
            if(last!.Value-recovery!.Value>=1000){Waiting=false;Reason=WaitReason.None;recovery=null;}
        }
        return Waiting;
    }
}
