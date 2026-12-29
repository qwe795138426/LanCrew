using HarmonyLib;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static void WaitLifecycleFaults(){
        // UI polls lag behind the receipt clock. A later stamp can already be older
        // than the entire silence grace when a long frame finally ends.
        // A single stale high loss estimate must not override an already learned jitter grace.
        var jitter=new LinkWait();
        for(ulong i=0;i<20;i++)jitter.Step(i*500,i*500,false,0,false,i%2==0?1000:250);
        ulong learned=jitter.GraceMs;Check(learned>3000,"jitter fixture");
        for(ulong dt=0;dt<=3000;dt+=500)
            Check(!jitter.Step(10000+dt,10000,false,.92),"single repeated loss sample opened wait before adaptive silence deadline");
        Check(jitter.Step(10000+learned,10000,false,.92),"real silence hidden by filtering");
        var sustained=new LinkWait();
        for(ulong i=0;i<20;i++)sustained.Step(i*500,i*500,false,0,false,i%2==0?1000:250);
        Check(!sustained.Step(10000,10000,false,.92) && !sustained.Step(11000,11000,false,.95) &&
            sustained.Step(13000,11000,false,.95),"confirmed sustained heavy loss did not trigger");
        Console.WriteLine($"PASS repeated loss estimate kept learned grace {learned}ms; distinct sustained loss still waits at 3000ms");
        Check(sustained.Reason==WaitReason.Loss && jitter.Reason==WaitReason.Silence && jitter.SilenceMs==learned,"loss/silence reason");
        Check(sustained.Step(13500,13500,false,.05) && sustained.Reason==WaitReason.Checking &&
              !sustained.Step(14500,14500,false,.05) && sustained.Reason==WaitReason.None,"premature recovery indicator");
        var loadingLink=new LinkWait();loadingLink.Step(0,0,true,0);
        Check(loadingLink.Step(8000,0,true,0) && loadingLink.Reason==WaitReason.Loading,"loading mislabeled as outage");
        // A tunnel may return well before the original native game session does.
        var blackout=new LinkWait();blackout.Step(0,0,false,0);
        for(ulong tick=500;tick<=50000;tick+=500){
            bool wait=blackout.Step(tick,tick<15000?0UL:null,false,tick<23000?1:0);
            Check(wait==(tick>=3000),"tunnel restart or empty samples faked native recovery");
        }
        Check(blackout.SilenceMs==50000 && blackout.Reason==WaitReason.Silence,"long blackout lost silence clock");
        Check(blackout.Step(50500,50500,false,0) && blackout.Step(51000,null,false,double.NaN) &&
              blackout.Step(51500,51500,false,0) && !blackout.Step(52500,52500,false,0),"interrupted recheck released early");
        var replaced=new LinkWait();replaced.Step(0,0,false,0);replaced.Step(3100,0,false,1);
        Check(replaced.Step(3200,3200,false,0),"one sample released old source");
        replaced=replaced.Replacement();
        Check(replaced.Step(4200,4200,false,0) && replaced.Step(4700,4200,false,0) &&
              !replaced.Step(5200,5200,false,0),"new stats object inherited recovery credit");
        Check(!replaced.Replacement().Waiting,"healthy replacement forced wait");
        Console.WriteLine("PASS 50s blackout, incomplete native recovery, replaced source and fresh pair");
        var delayed=new LinkWait();
        delayed.Step(0,0,false,0);
        Check(!delayed.Step(5000,1000,false,0,true),"first long frame missed catch-up");
        for(ulong now=10000;now<=30000;now+=5000){
            bool waiting=delayed.Step(now,now-4000,false,0,true);
            Console.WriteLine($"stalled poll now={now} receipt={now-4000} waiting={waiting}");
            Check(waiting,"obsolete advancing receipts rearmed catch-up on repeated stalls");
        }
        Check(delayed.Step(31000,31000,false,0) && !delayed.Step(32000,32000,false,0),"clean receipts failed to release after stalls");

        var tx=new WaitPulse();var link=new LinkWait();
        var setEpoch=AccessTools.PropertySetter(typeof(QuickReload),"Epoch");
        var oldEpoch=QuickReload.Epoch;
        try{
            AdmissionTransport.Reset();var room=AdmissionTransport.Session;
            setEpoch.Invoke(null,[1UL]);
            ulong now=100;
            link.Step(now,now,false,0);
            for(int cycle=0;cycle<100;cycle++){
                bool loading=cycle%2==0;
                ulong threshold=loading?8000UL:3000UL;
                Check(!link.Step(now+threshold-1,now,loading,0),"early wait");
                now+=threshold;
                Check(link.Step(now,null,loading,0),"missed blackout");
                var wait=tx.Send(room,1,42,now)!;
                AdmissionTransport.AcceptWait(wait,now);
                Check(AdmissionTransport.TeamWait(now)==42,"missed team wait");
                Check(link.Step(now+100,now+100,false,0) && link.Step(now+1100,now+100,false,0) &&
                    link.Step(now+1150,now+50,false,0) && link.Step(now+1200,now+3000,false,0) &&
                    link.Step(now+1600,null,false,0),"duplicate, backwards, future or missing receipt released wait");
                Check(link.Step(now+2000,now+2000,false,0) && !link.Step(now+3000,now+3000,false,0),"stable pair did not release");
                now+=3000;
                var clear=tx.Send(room,1,0,now)!;
                AdmissionTransport.AcceptWait(clear,now);AdmissionTransport.AcceptWait(wait,now);
                Check(AdmissionTransport.TeamWait(now)==0,"late wait undid clear");
            }
            var prior=tx.Send(room,1,42,++now)!;
            AdmissionTransport.AcceptWait(prior,now);
            setEpoch.Invoke(null,[2UL]);
            var late=tx.Send(room,1,43,++now)!;
            AdmissionTransport.AcceptWait(late,now);
            Check(AdmissionTransport.TeamWait(now)==0,"old epoch leaked wait");
            var next=tx.Send(room,2,42,++now)!;
            AdmissionTransport.AcceptWait(next,now);
            Check(AdmissionTransport.TeamWait(now)==42,"new epoch wait lost");
            AdmissionTransport.Reset();
            AdmissionTransport.AcceptWait(next,++now);
            Check(AdmissionTransport.TeamWait(now)==0,"late old room wait leaked");
            var first=new WaitPulse().Send(AdmissionTransport.Session,2,43,++now)!;
            AdmissionTransport.AcceptWait(first,now);
            Check(AdmissionTransport.TeamWait(now)==43,"new room inherited sequence floor");
            Check(AdmissionTransport.TeamWait(now+WaitPulse.Lease)==0,"lost clear pinned new room");
        }finally{setEpoch.Invoke(null,[oldEpoch]);AdmissionTransport.Reset();}
        Console.WriteLine("PASS 100 wait/clear cycles, loading, invalid receipts, fresh recovery, epoch and room turnover (managed)");
    }
}
