using Godot;
using Sts2LanCoop.Core;

namespace LanCrew;

// Fixed storage and at most one repaint per second, only while the HUD is expanded.
internal sealed partial class NetworkGraph : Control
{
    private readonly NetworkPoint[] points=new NetworkPoint[NetworkHealth.Capacity];
    private int count;
    private long at=-1;
    private ulong peer;
    internal ulong Peer=>peer;
    internal int Ceiling {get;private set;}=500;
    internal string PeakText {get;private set;}="暂无延迟样本";
    private double? peak;
    internal static (int Limit,double? Peak) Range(ReadOnlySpan<NetworkPoint> samples){
        double? high=null;
        foreach(var sample in samples)if(sample.Rtt is >0 and <=60000 && (high==null || sample.Rtt>high))high=sample.Rtt;
        int top=high switch {null or <=500=>500,<=1000=>1000,<=2500=>2500,<=5000=>5000,<=10000=>10000,<=30000=>30000,_=>60000};
        return (top,high);
    }
    public NetworkGraph(){Draw+=Render;}
    internal void Refresh(Plugin.Traffic traffic,long now,out ulong selected){
        long bucket=now/1000*1000;
        if(bucket!=at){
            at=bucket;count=traffic.History(points,now,out peer);
            var range=Range(points.AsSpan(0,count));Ceiling=range.Limit;
            if(range.Peak!=peak){
                peak=range.Peak;PeakText=peak is {} value?$"峰值 {value:0} ms":"暂无延迟样本";
            }
            QueueRedraw();
        }
        selected=peer;
    }
    internal static float RttY(double rtt,float height,int ceiling=500)=>(float)((1-Math.Clamp(rtt,0,ceiling)/ceiling)*Math.Max(0,height-2))+1;
    internal static float TimeX(long sample,long now,float width)=>(float)Math.Clamp((sample-(now-59000))/59000d,0,1)*Math.Max(0,width-2)+1;
    internal static bool Connect(NetworkPoint a,NetworkPoint b)=>a.Rtt.HasValue && b.Rtt.HasValue && b.At-a.At==1000;
    private void Render(){
        float h=Size.Y,w=Size.X;
        DrawRect(new Rect2(0,0,w,h),new Color("0d1b27"));
        for(int i=1;i<=3;i++)DrawLine(new(0,h*i/4),new(w,h*i/4),new Color("223c48"));
        DrawLine(new(0,h-1),new(w,h-1),new Color("51666a"));
        for(int i=0;i<count;i++){
            var p=points[i];float x=TimeX(p.At,at,w);
            if(p.Rtt is double rtt){
                var pos=new Vector2(x,RttY(rtt,h,Ceiling));
                DrawCircle(pos,2,new Color(rtt>500?"f3d397":"9de4ce"));
                if(i>0 && Connect(points[i-1],p))DrawLine(new(TimeX(points[i-1].At,at,w),RttY(points[i-1].Rtt!.Value,h,Ceiling)),pos,new Color("9de4ce"),1.5f);
            }
            if(p.Loss>=.015)DrawLine(new(x,h-8),new(x,h-1),new Color("ffac99"),2);
        }
    }
}
