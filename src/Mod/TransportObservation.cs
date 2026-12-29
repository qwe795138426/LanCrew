using System.Diagnostics;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

internal static class TransportObservation
{
    internal readonly record struct Stamp(ulong Generation,long At);
    private static object? owner;
    private static bool host;
    private static int thread;
    private static ulong generation=1;
    private static TransportMetrics metrics;
    internal static bool Owns(object transport)=>LanSession.Active &&
        (ReferenceEquals(transport,LanSession.HostedService?.NetHost) ||
         LanSession.ClientService is NetClientGameService live && ReferenceEquals(transport,live.NetClient));
    internal static void Bind(object transport)
    {
        if(ReferenceEquals(owner,transport) || !Owns(transport))return;
        Reset();owner=transport;thread=System.Environment.CurrentManagedThreadId;
        host=ReferenceEquals(transport,LanSession.HostedService?.NetHost);
    }
    internal static void Reset()
    {
        if(owner!=null && metrics.HasSamples)Print(metrics.Snapshot(),"end");
        owner=null;thread=0;metrics=default;generation++;
    }
    private static bool Current(object transport)=>ReferenceEquals(owner,transport) &&
        thread==System.Environment.CurrentManagedThreadId && Owns(transport);
    private static bool Current(object transport,Stamp stamp)=>stamp.Generation==generation && Current(transport);
    internal static Stamp Begin(object transport)=>Current(transport)?new(generation,Stopwatch.GetTimestamp()):default;
    internal static bool Poll(ENetConnection connection,out ENetServiceData? data,object transport)
    {
        var stamp=Begin(transport);data=null;
        try{return connection.TryService(out data);}
        finally{
            if(Current(transport,stamp)){
                var type=data?.type;
                metrics.Poll(stamp.At,Stopwatch.GetTimestamp(),type==ENetConnection.EventType.Receive,
                    data?.packetData?.Length??0,type==ENetConnection.EventType.Connect,type==ENetConnection.EventType.Disconnect);
            }
        }
    }
    internal static void Dispatched(object transport,Stamp stamp)
    {
        if(Current(transport,stamp))metrics.Dispatched(stamp.At,Stopwatch.GetTimestamp());
    }
    internal static void Sent(object transport,Stamp stamp,int length,bool fault)
    {
        if(Current(transport,stamp))metrics.Sent(stamp.At,Stopwatch.GetTimestamp(),length,fault);
    }
    internal static void Flushed(object transport,Stamp queued,Stamp began)
    {
        if(Current(transport,queued) && Current(transport,began))metrics.Flushed(queued.At,began.At,Stopwatch.GetTimestamp());
    }
    internal static void Slice(object transport,bool limited,bool recovering)
    {
        if(!Current(transport))return;
        metrics.Slice(limited,recovering);
        if(metrics.Roll(Stopwatch.GetTimestamp(),out var report))Print(report,"window");
    }
    private static void Print(TransportReport report,string phase)
    {
        // Diagnostics are advisory even during native teardown or a broken log sink.
        try{Console.WriteLine($"[LanCrew Transport] role={(host?"host":"client")} phase={phase} {OwnerTransportLoop.DiagnosticContext(owner)} {report.Text}");}catch{}
    }
}
