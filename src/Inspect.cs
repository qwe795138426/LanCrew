using Godot;
using HarmonyLib;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
namespace LanCrew;
public static partial class Plugin
{
    static WeakReference<LanPanel>? checkedPanel;
    internal static void ForgetInspection(object panel){
        if(checkedPanel==null||!checkedPanel.TryGetTarget(out var owner)||ReferenceEquals(owner,panel)){
            checkedPanel=null;checkedSession="";checkedAddress=null;checkedScan=null;comparison="";checkedAt=0;
        }
    }
    static string checkedSession="",comparison="";
    static Endpoint? checkedAddress;
    static long checkedAt;
    static long? checkedScan;
    static bool FreshCheck(string session,long now)=>checkedPanel?.TryGetTarget(out var panel)==true && checkedAddress is {} address &&
        session.Length>0 && session==checkedSession && panel.ShowsInspection(address,session) && now-checkedAt is >=0 and <60000 &&
        checkedScan.HasValue && checkedScan==ModSyncInventory.Saves.PreviewScan;
    internal static void Inspect(LanPanel __instance,AdmissionMessage __0)=>Guard(()=>{
        object Field(string key)=>AccessTools.Field(__instance.GetType(),key).GetValue(__instance)!;
        var slots=(Node)Field("_slots");
        var endpoint=(Endpoint)Field("_inspectedEndpoint");
        string messages;
        try {
            var map=new NativeMessageMap(NativeMessageCompatibility.Capture(),__0.NativeMessages);
            messages=map.ChangedCount==0?"原版消息类型与编号一致。":$"原版消息集合一致，{map.ChangedCount} 个编号将在入房时映射。";
        }catch(InvalidDataException ex){messages=ex.Message;}
        catch(Exception){messages="无法读取本机原版消息表，请核对游戏构建。";}
        NativeUi.Label(slots,messages,21);
        var label=(Label)Call("NativeUi","Label",slots,"正在对照房主的模组清单…",21,false)!;
        if(checkedPanel?.TryGetTarget(out var owner)==true && ReferenceEquals(owner,__instance) && checkedAddress==endpoint && FreshCheck(__0.Session,System.Environment.TickCount64))label.Text=comparison;
        else { ForgetInspection(__instance);_=Compare(__instance,label,endpoint,__0.Session); }
    });
    static async Task Compare(LanPanel panel,Label label,Endpoint endpoint,string session) {
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        bool exiting=false;
        void Stop(){exiting=true;cancel.Cancel();}
        bool Current()=>!exiting && GodotObject.IsInstanceValid(label) && label.IsInsideTree() && !label.IsQueuedForDeletion() && panel.ShowsInspection(endpoint,session);
        label.TreeExiting+=Stop;
        try {
            var profile=await (Task<SyncProfile>)Call("ModSyncTransport","ReadProfile",label.GetTree(),endpoint,cancel.Token)!;
            cancel.Token.ThrowIfCancellationRequested();
            if(!Current())return;
            if(profile.Session.Length>0 && profile.Session!=session)throw new IOException("房间已变化。");
            await ModSyncInventory.EnsureFresh().WaitAsync(cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if(!Current())return;
            var local=ModSyncInventory.Saves.Preview(out var scan);
            if(local.Count==0)throw new IOException("本机清单尚未就绪。");
            var text=Diff(profile,local,Prop<string>("GameBuild","Version"),LanCapability.Android);
            if(!Current())return;
            if(profile.Session==session && session.Length>0){
                checkedPanel=new(panel);checkedScan=scan;checkedSession=session;checkedAddress=endpoint;comparison=text;checkedAt=System.Environment.TickCount64;
            }
            label.Text=text;
        }catch(Exception ex){ if(Current())
            label.Text=ex is InvalidDataException ? ex.Message : "无法核对模组，请手动确认双方版本。"; }
        finally{ if(GodotObject.IsInstanceValid(label))label.TreeExiting-=Stop; }
    }
    internal static string Diff(SyncProfile profile,List<SyncMod> local,string version,bool mobileGuest=false) {
        var lines=new List<string>();
        if(profile.Game!=version)lines.Add(LobbyDiagnostics.Game(profile.Game,version));
        // Save snapshots omit file lists and retain runtime fingerprints. Mobile launchers
        // may rewrite manifests; only the actual join check can compare their binaries.
        var mobile=mobileGuest||profile.Platform==ModSyncRules.AndroidPlatform;
        var required=ModSyncRules.Required(profile);
        var host=profile.Mods.ToDictionary(x=>x.Id,StringComparer.OrdinalIgnoreCase);
        var here=local.Where(x=>x.Loaded).ToDictionary(x=>x.Id,StringComparer.OrdinalIgnoreCase);
        bool Conflict(string id)=>ModSyncRules.ConflictingIds.Contains(id,StringComparer.OrdinalIgnoreCase);
        // Keep actionable conflicts above the display cap, even with many cosmetic differences.
        foreach(var id in host.Keys.Union(here.Keys,StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(Conflict).ThenByDescending(id=>id==ModSyncRules.CoreId)
            .ThenByDescending(id=>required.Contains(id)||here.GetValueOrDefault(id)?.Gameplay==true)) {
            var a=host.GetValueOrDefault(id);var b=here.GetValueOrDefault(id);
            if(Conflict(id)){
                lines.Add($"网络冲突清单 · {LobbyDiagnostics.Field(id)}：房主 {(a==null?"未启用":LobbyDiagnostics.Field(a.Version))} / 本机 {(b==null?"未启用":LobbyDiagnostics.Field(b.Version))}。请核对重复功能，停用冲突项后重启。");
                continue;
            }
            bool needed=required.Contains(id);
            if(!needed && b?.Gameplay==true){
                var side=a==null?"未启用":LobbyDiagnostics.Field(a.Version)+"（可选）";
                lines.Add($"额外玩法 · {LobbyDiagnostics.Field(id)}：房主 {side} / 本机 {LobbyDiagnostics.Field(b.Version)}。请在本机停用后重启。");
                continue;
            }
            if(a!=null && b!=null && a.Version==b.Version && (!needed||mobile||ModSyncRules.SameContent(profile,a,b)))continue;
            var pair=a!=null&&b!=null?LobbyDiagnostics.Versions(a,b):
                $"{LobbyDiagnostics.Field(id)}：房主 {(a==null?"未启用":LobbyDiagnostics.Field(a.Version))} / 本机 {(b==null?"未启用":LobbyDiagnostics.Field(b.Version))}";
            lines.Add((needed?"必需 · ":"可选 · ")+pair);
        }
        var note=mobile?"手机端清单可能被改写，文件差异以连接时复核为准。":"";
        return note+(lines.Count==0?"已启用模组版本一致，仍需连接时复核。":string.Join("\n",lines.Take(15))+
            (lines.Count>15?$"\n另有 {lines.Count-15} 项":"")+"\n请统一必需项的版本、文件和启用状态后重启。可选差异不一定冲突。");
    }
}
