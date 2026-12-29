namespace Sts2LanCoop.Mod;

internal static class CrewLayout
{
    internal static (float X,float Y,float Scale) Fit(float width,float height,float w,float h,float top,float bottom)=>Fit(width,height,w,h,top,bottom,100);
    internal static (float X,float Y,float Scale) Fit(float width,float height,float w,float h,float top,float bottom,int percent)
    {
        float space=Math.Max(0,height-top-bottom);
        float fit=Math.Min(Math.Max(0,width-32)/w,Math.Max(0,space-24)/h);
        float scale=Math.Min(fit,Math.Min(1.15f,fit)*Math.Clamp(percent,50,150)/100f);
        return ((width-w*scale)/2,top+(space-h*scale)/2,scale);
    }
    internal static bool Local(bool steam,bool? preference)=>!steam || preference!=false;
    internal static string Initial(bool local,bool canHost)=>!local?"SteamTab":canHost?"CreateLan":"JoinLan";
    internal static string RoomStatus(Sts2LanCoop.Core.AdmissionMessage room)=>
        room.Running?"对局进行中，请等待房主重建。":
        room.Resume?$"续局需要 {room.Count} 人。点击连接后选择角色，预留有效期 30 秒。":"新房间可加入，连接后进入选角大厅。";
}
