using System.Diagnostics;

namespace Sts2LanCoop.Core;

internal struct TransportDuration
{
    internal long Count,Total,Peak;
    internal void Add(long elapsed){elapsed=Math.Max(0,elapsed);Count++;Total+=elapsed;Peak=Math.Max(Peak,elapsed);}
    internal readonly double MeanMs=>Count==0?0:Ms(Total)/(double)Count;
    internal readonly double PeakMs=>Ms(Peak);
    internal static double Ms(long ticks)=>ticks*1000d/Stopwatch.Frequency;
}

internal readonly record struct TransportReport(long Polls,long Receives,long ReceivedBytes,long Connects,long Disconnects,
    long Sends,long SendPayloadBytes,long SendFaults,long BudgetStops,long RecoverySlices,long MaxPollGap,
    TransportDuration Service,TransportDuration Dispatch,TransportDuration Send,TransportDuration FlushWait,TransportDuration Flush)
{
    internal bool LocalDelay=>TransportDuration.Ms(MaxPollGap)>=100 || Service.PeakMs>=20 || Dispatch.PeakMs>=20 ||
        Send.PeakMs>=20 || FlushWait.PeakMs>=100 || Flush.PeakMs>=20;
    // These are managed/native API boundaries, NOT wire receipt/transmit timestamps.
    // No identity, endpoint, payload, estimated one-way latency or invented heartbeat.
    internal string Text=>FormattableString.Invariant($"pollCalls={Polls} rxEvents={Receives} rxBytes={ReceivedBytes} connects={Connects} disconnects={Disconnects} sendCalls={Sends} sendPayloadBytes={SendPayloadBytes} sendFaults={SendFaults} pollGapMaxMs={TransportDuration.Ms(MaxPollGap):0.###} serviceAvgMs={Service.MeanMs:0.###} serviceMaxMs={Service.PeakMs:0.###} dispatchAvgMs={Dispatch.MeanMs:0.###} dispatchMaxMs={Dispatch.PeakMs:0.###} sendAvgMs={Send.MeanMs:0.###} sendMaxMs={Send.PeakMs:0.###} flushWaitAvgMs={FlushWait.MeanMs:0.###} flushWaitMaxMs={FlushWait.PeakMs:0.###} flushAvgMs={Flush.MeanMs:0.###} flushMaxMs={Flush.PeakMs:0.###} budgetStops={BudgetStops} recoverySlices={RecoverySlices} attribution={(LocalDelay?"local-delay-observed":"link-or-peer-unresolved")} wireQueue=unmeasured oneWay=unmeasured");
}

// One fixed-size accumulator per current endpoint, updated only by its owner.
// Stopwatch durations include preemption: they are wall time, not CPU time.
internal struct TransportMetrics
{
    private long start,lastPoll,maxPollGap,polls,receives,bytes,connects,disconnects,sends,sendBytes,sendFaults,stops,recovery;
    private bool started,polled;
    private TransportDuration service,dispatch,send,flushWait,flush;
    private void Touch(long now){if(!started){start=now;started=true;}}
    internal void Poll(long began,long ended,bool received,int length,bool connected=false,bool disconnected=false)
    {
        Touch(began);
        if(polled)maxPollGap=Math.Max(maxPollGap,Math.Max(0,began-lastPoll));
        polled=true;lastPoll=began;polls++;service.Add(ended-began);
        if(received){receives++;bytes+=Math.Max(0,length);}
        if(connected)connects++;
        if(disconnected)disconnects++;
    }
    internal void Dispatched(long began,long ended){Touch(began);dispatch.Add(ended-began);}
    internal void Sent(long began,long ended,int length,bool fault)
    {
        Touch(began);sends++;sendBytes+=Math.Max(0,length);if(fault)sendFaults++;send.Add(ended-began);
    }
    internal void Flushed(long queued,long began,long ended){Touch(queued);flushWait.Add(began-queued);flush.Add(ended-began);}
    internal void Slice(bool limited,bool recovering){if(limited)stops++;if(recovering)recovery++;}
    internal readonly TransportReport Snapshot()=>new(polls,receives,bytes,connects,disconnects,sends,sendBytes,sendFaults,
        stops,recovery,maxPollGap,service,dispatch,send,flushWait,flush);
    internal readonly bool HasSamples=>polls+sends+flush.Count>0;
    internal bool Roll(long now,out TransportReport report)
    {
        report=default;
        if(!started || now-start<Stopwatch.Frequency*10)return false;
        report=Snapshot();
        // Carry only the last actual service call across windows, never across rooms.
        long previous=lastPoll;bool hadPoll=polled;
        this=default;start=now;started=true;lastPoll=previous;polled=hadPoll;
        return true;
    }
}
