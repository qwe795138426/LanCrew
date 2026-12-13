using Godot;
using HarmonyLib;
using Sts2LanCoop.Core;
namespace LanCrew;
public static partial class Plugin
{
    static void AddWait(object __instance,object __1)=>Guard(()=>{
        if(__1.ToString()=="Settings")Configure(__instance);
        if(__1.ToString()!="Join")return;
        var t=__instance.GetType();
        object Get(string key)=>AccessTools.Field(t,key).GetValue(__instance)!;
        void Set(string key,object? value)=>AccessTools.Field(t,key).SetValue(__instance,value);
        void Busy(bool value)=>AccessTools.Method(t,"SetBusy").Invoke(__instance,[value]);
        var input=(LineEdit)Get("_address");var status=(Label)Get("_status");
        var layer=(Node)Get("_layer");
        Button(input.GetParent(),"CrewWait","等待房主重建",async ()=>{
            if((bool)Get("_busy")||Get("_joinBlock")!=null)return;
            if(!Endpoint.TryParse(input.Text,out var ep,out var error)){status.Text=error;return;}
            using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var token=stop.Token;
            bool found=false;
            bool Current()=>!token.IsCancellationRequested && !(bool)Get("_disposed") && GodotObject.IsInstanceValid(layer) && !layer.IsQueuedForDeletion() && GodotObject.IsInstanceValid(input) && Endpoint.TryParse(input.Text,out var current,out _) && current==ep;
            try {
                Set("_requestCancel",stop);Busy(true);
                var tree=layer.GetTree();
                for(int i=1;Current();i++) {
                    status.Text=$"等待续局大厅 · 第 {i} 次检查";
                    AdmissionMessage? room=null;
                    try {room=await (Task<AdmissionMessage>)Call("AdmissionTransport","Request",tree,ep,new AdmissionMessage(),token)!;}
                    catch(IOException){}catch(TimeoutException){}
                    token.ThrowIfCancellationRequested();
                    if(!Current())break;
                    if(room is {Resume:true,Running:false}) {
                        SavedRoleChoice.Validate(room);
                        Set("_inspected",room);Set("_inspectedEndpoint",ep);found=true;break;
                    }
                    await Task.Delay(4000,token);
                }
            } catch(OperationCanceledException) {if(GodotObject.IsInstanceValid(status))status.Text="等待已取消或超时。";}
            catch(Exception e){if(GodotObject.IsInstanceValid(status))status.Text=e.GetBaseException().Message;}
            finally {Set("_requestCancel",null);if(!(bool)Get("_disposed"))Busy(false);}
            if(found && Current())Guard(()=>AccessTools.Method(t,"Join").Invoke(__instance,null));
        });
        Call("NativeUi","FocusLoop",layer);
    });
    static void Role(object __instance)=>Guard(()=>{
        var selected=AccessTools.Field(__instance.GetType(),"_selected");
        var room=(AdmissionMessage)AccessTools.Field(__instance.GetType(),"_room").GetValue(__instance)!;
        if(selected.GetValue(__instance)==null && SavedRoleChoice.CanSelect(room,Settings.PlayerId)) selected.SetValue(__instance,Settings.PlayerId);
    });
    static string checkedSession="",comparison="";
    static Endpoint? checkedAddress;
    static long checkedAt;
    static bool FreshCheck(string session,long now)=>session.Length>0&&session==checkedSession&&now-checkedAt is >=0 and <60000;
    static void Inspect(object __instance,AdmissionMessage __0)=>Guard(()=>{
        object Field(string key)=>AccessTools.Field(__instance.GetType(),key).GetValue(__instance)!;
        var slots=(Node)Field("_slots");
        var endpoint=(Endpoint)Field("_inspectedEndpoint");
        var label=(Label)Call("NativeUi","Label",slots,"正在对照房主的模组清单…",21,false)!;
        if(checkedAddress==endpoint && FreshCheck(__0.Session,System.Environment.TickCount64))label.Text=comparison;
        else _=Compare(label,endpoint,__0.Session);
    });
    static async Task Compare(Label label,Endpoint endpoint,string session) {
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        void Stop()=>cancel.Cancel();
        label.TreeExiting+=Stop;
        try {
            var profile=await (Task<SyncProfile>)Call("ModSyncTransport","ReadProfile",label.GetTree(),endpoint,cancel.Token)!;
            if(cancel.IsCancellationRequested || !GodotObject.IsInstanceValid(label) || !label.IsInsideTree())return;
            if(profile.Session.Length>0 && profile.Session!=session)throw new IOException("房间已变化。");
            var local=Prop<List<SyncMod>>("ModSyncInventory","LastProfile");
            if(local.Count==0)throw new IOException("本机清单尚未就绪。");
            label.Text=Diff(profile,local,Prop<string>("GameBuild","Version"));
            if(profile.Session==session && session.Length>0){
                checkedSession=session;checkedAddress=endpoint;comparison=label.Text;checkedAt=System.Environment.TickCount64;
            }
        }catch(Exception){ if(GodotObject.IsInstanceValid(label)&&label.IsInsideTree())label.Text="无法核对模组，请手动确认双方版本。"; }
        finally{ if(GodotObject.IsInstanceValid(label))label.TreeExiting-=Stop; }
    }
    static string Diff(SyncProfile profile,List<SyncMod> local,string version) {
        Dictionary<string,SyncMod> Index(IEnumerable<SyncMod> list)=>list.Where(x=>x.Loaded).ToDictionary(x=>x.Id,StringComparer.OrdinalIgnoreCase);
        var host=Index(profile.Mods);var here=Index(local);
        var lines=new List<string>();
        if(profile.Game!=version)lines.Add($"游戏：房主 {profile.Game} · 本机 {version}");
        var required=ModSyncRules.Required(profile);
        foreach(var id in host.Keys.Union(here.Keys,StringComparer.OrdinalIgnoreCase)) {
            var a=host.GetValueOrDefault(id);var b=here.GetValueOrDefault(id);
            if(a!=null && b!=null && a.Version==b.Version)continue;
            var kind=required.Contains(id)||b?.Gameplay==true?"玩法":"可选";
            lines.Add($"{kind} · {id}   房主 {a?.Version??"未启用"} / 本机 {b?.Version??"未启用"}");
        }
        return lines.Count==0?"已启用模组版本一致。":string.Join("\n",lines.Take(15))+(lines.Count>15?$"\n另有 {lines.Count-15} 项":"");
    }
}
