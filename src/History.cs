using Godot;
using System.Text.Json;
using System.Security.Cryptography;
using Sts2LanCoop.Core;
namespace LanCrew;
public static partial class Plugin
{
    // Keep the native run bytes and multiplayer identity unchanged. Namespace only the catalog key.
    const string Prefix="crew:";
    static string Source(RunEntry e)=>e.SourceKey.StartsWith(Prefix+e.Id+":",StringComparison.Ordinal)?e.SourceKey[(Prefix.Length+33)..]:e.SourceKey;
    static void PreserveKey(RunCatalog __instance,ref RunEntry __0) {
        if(__0.Kind!=RunKind.Lan || !Guid.TryParseExact(__0.Id,"N",out _) ||
           !File.Exists(Path.Combine(__instance.RootPath,__0.Id,"manifest.json")))return;
        var previous=__instance.Read(__0.Id);
        if(!previous.SourceKey.StartsWith(Prefix,StringComparison.Ordinal))return;
        if(Source(previous)!=Source(__0))throw new InvalidDataException("回溯对局来源不一致，已停止写入。");
        __0=__0 with {SourceKey=previous.SourceKey};
    }
    static bool MatchBranch(RunEntry __1,string __2,ref bool __result) {
        if(__1.Kind!=RunKind.Lan)return true;
        var active=Prop<RunEntry?>("SaveLibrary","ActiveEntry");
        if(active==null || !active.SourceKey.StartsWith(Prefix,StringComparison.Ordinal) || Source(active)!=__2)return true;
        __result=__1.Id==active.Id && __1.SourceKey==active.SourceKey;
        return false;
    }
    static void Backup(RunCatalog c,RunEntry parent,string reason="回溯") {
        var bytes=c.ReadPayload(parent);
        var vault=Vault(c);
        var last=vault.Inspect().Select(i=>i.Entry).OfType<RunEntry>()
            .Where(e=>e.Owner==parent.Owner && Automatic(vault,e)).MaxBy(e=>e.SavedAt);
        if(last!=null && last.PayloadHash==parent.PayloadHash && Source(last)==Source(parent)
           && last.GameVersion==parent.GameVersion && last.ModEnvironment==parent.ModEnvironment) {
            try {
                if(vault.ReadPayload(last).AsSpan().SequenceEqual(bytes)) {
                    Guard(()=>TrimVault(vault,parent.Owner));
                    return;
                }
            } catch(IOException){} catch(InvalidDataException){}
        }
        var id=parent.Revision;
        if(vault.IsRetired(id,""))id=Guid.NewGuid().ToString("N");
        if(!File.Exists(Path.Combine(vault.RootPath,id,"manifest.json")))
            vault.Commit(parent with {Id=id,SourceKey=Prefix+id+":"+Source(parent),Name="自动 · "+reason},bytes);
        if(!vault.ReadPayload(vault.Read(id)).AsSpan().SequenceEqual(bytes))throw new IOException("备份校验失败。");
        Guard(()=>TrimVault(vault,parent.Owner));
    }
    static void Pin(RunCatalog __instance,RunEntry __0,ref string[] __1) {
        if(__0.Kind!=RunKind.Lan)return;
        try { __1=__1.Concat(Floors(__instance,__0).Select(e=>e.Revision)).Distinct().ToArray(); }
        catch(Exception ex){Console.Error.WriteLine("[LanCrew] "+ex.Message);}
    }
    static string Plain(string path) {
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new IOException("不读取链接存档。");
        return path;
    }
    static string Root(RunCatalog c,RunEntry e) => Plain(Path.Combine(Plain(Path.Combine(c.RootPath,e.Id)),"revisions"));
    static IEnumerable<RunEntry> Floors(RunCatalog c,RunEntry current) {
        if(c.Read(current.Id).Revision!=current.Revision)throw new IOException("存档已更新。");
        var list=new List<RunEntry>();
        foreach(var path in Directory.EnumerateDirectories(Root(c,current))) {
            if(!Guid.TryParseExact(Path.GetFileName(path),"N",out _))continue;
            try {
                var summary=Plain(Path.Combine(Plain(path),"summary.json"));
                if(new FileInfo(summary).Length>4194304)continue;
                var e=JsonSerializer.Deserialize<RunEntry>(File.ReadAllBytes(summary));
                if(e!=null && e.Kind==RunKind.Lan && e.Id==current.Id && e.Revision==Path.GetFileName(path) && e.Owner==current.Owner && e.SourceKey==current.SourceKey && e.GameVersion==current.GameVersion && e.PlayerCount==current.PlayerCount && e.Slots.Select(s=>s.NativeId).Order().SequenceEqual(current.Slots.Select(s=>s.NativeId).Order()))list.Add(e);
            } catch(Exception ex){Console.Error.WriteLine("[LanCrew] Skipping revision: "+ex.Message);}
        }
        return list.OrderByDescending(e=>e.SavedAt).DistinctBy(e=>(e.Act,e.Floor)).Take(12);
    }
    static RunEntry Branch(RunCatalog c,RunEntry parent,string revision) {
        var e=Floors(c,parent).Single(x=>x.Revision==revision && x.Revision!=parent.Revision);
        var data=ReadPoint(c,parent,e);
        ValidateSnapshot(e,data);
        Backup(c,parent);
        var id=Guid.NewGuid().ToString("N");
        return c.Commit(e with {Id=id,SourceKey=Prefix+id+":"+Source(e),Name=$"回溯 · 第{e.Act}幕 {e.Floor}层 · {DateTime.Now:MM-dd HH:mm}"},data);
    }
    static byte[] ReadPoint(RunCatalog c,RunEntry parent,RunEntry e) {
        if(c.Read(parent.Id).Revision!=parent.Revision||!Guid.TryParseExact(e.Revision,"N",out _))throw new IOException("存档已变化");
        var file=Plain(Path.Combine(Plain(Path.Combine(Root(c,parent),e.Revision)),"native-run.save"));
        if(new FileInfo(file).Length is <=0 or >16777216)throw new IOException("存档大小异常。");
        var data=File.ReadAllBytes(file);
        if(Convert.ToHexString(SHA256.HashData(data))!=e.PayloadHash)throw new IOException("楼层存档校验未通过。");
        if(string.IsNullOrEmpty(Source(e)))throw new IOException("旧存档缺少对局标识，无法安全回溯。");
        return data;
    }
    static void History(Control menu,Action<RunEntry> launch) {
        if(menu.HasNode("CrewHistory") || Active)return;
        Call("RunStorage","RequireIdle");
        var c=Catalog;
        var entries=new List<RunEntry>();
        var page=(Control)Activator.CreateInstance(Mod("NativePage"))!;
        page.Name="CrewHistory";
        void Set(string key,object value)=>page.GetType().GetProperty(key)!.SetValue(page,value);
        Set("Heading","存档管理 · 楼层回溯");Set("CloseRequested",(Action)page.QueueFree);menu.AddChild(page);
        var container=(Node)page.GetType().GetProperty("Body")!.GetValue(page)!;
        var tabs=new TabBar();container.AddChild(tabs);
        foreach(var name in new[]{"最近对局","楼层回溯","备份库","收藏"})tabs.AddTab(name);
        var body=new VBoxContainer();container.AddChild(body);
        Button((Node)page.GetType().GetProperty("Footer")!.GetValue(page)!,"Back","返回",page.QueueFree);
        void Text(string s)=>Call("NativeUi","Label",body,s,24,false);
        bool busy=false;
        var v=Vault(c);
        void Refresh(){
            if(!GodotObject.IsInstanceValid(page)||page.IsQueuedForDeletion())return;
            foreach(var child in body.GetChildren()){body.RemoveChild(child);child.QueueFree();}
            try{Render(tabs.CurrentTab);}catch(Exception ex){Text("无法显示列表："+ex.GetBaseException().Message);}
            Call("NativeUi","FocusLoop",page);
        }
        void Keep(RunEntry parent,RunEntry point) {
            if(busy)return;
            try {
                Call("RunStorage","RequireIdle");
                if(Catalog.RootPath!=c.RootPath||Settings.PlayerId!=point.Owner)throw new IOException("存档身份已变化");
                var bytes=point.Revision==parent.Revision?c.ReadPayload(parent):ReadPoint(c,parent,point);
                var id=Guid.NewGuid().ToString("N");
                var saved=v.Commit(point with {Id=id,Name="手动备份",SourceKey=Prefix+id+":"+Source(point)},bytes);
                if(!v.ReadPayload(saved).AsSpan().SequenceEqual(bytes))throw new IOException("备份校验失败");
                Toggle(v,saved);tabs.CurrentTab=3;
            }catch(Exception ex){Notice(menu,ex.GetBaseException().Message);}
        }
        void Render(int tab){
        if(tab>=2){
        var saved=v.Inspect().Select(i=>i.Entry).OfType<RunEntry>().Where(x=>x.Owner==Settings.PlayerId).OrderByDescending(x=>x.SavedAt).ToArray();
        Text($"自动备份 {saved.Count(x=>Automatic(v,x))}/{AutoLimit}   ·   收藏 {saved.Count(x=>Favorite(v,x))}");
        var visible=saved.Where(x=>Favorite(v,x)==(tab==3)).ToArray();
        if(visible.Length==0)Text(tab==3?"暂无收藏":"暂无未收藏备份");
        foreach(var item in visible) {
            var title=$"{item.Act}幕 {item.Floor}层 · {item.SavedAt.ToLocalTime():MM-dd HH:mm}";
            Text(item.Name+" · "+title);
            var row=new HBoxContainer();body.AddChild(row);
            row.AddThemeConstantOverride("separation",0);
            Button(row,"Favorite",Favorite(v,item)?"★ 已收藏":"☆ 收藏",()=>{
                if(!busy)try{Toggle(v,item);Refresh();}catch(Exception ex){Notice(menu,ex.Message);}
            });
            if(tab==2)Button(row,"Delete","删除备份",async ()=>{
                if(busy)return;busy=true;
                try{
                    if(!await Ask(page,"删除此备份？",item.Name+" · "+title+"\n仅删除此备份，操作不可撤销。","删除"))return;
                    if(!GodotObject.IsInstanceValid(page)||!page.IsVisibleInTree()||Catalog.RootPath!=c.RootPath)return;
                    Call("RunStorage","RequireIdle");DeleteBackup(c,item,Settings.PlayerId);Refresh();
                }catch(Exception ex){Guard(()=>Notice(menu,ex.GetBaseException().Message));}finally{busy=false;}
            });
            Button(row,"Restore","恢复副本",async ()=>{
                if(busy)return;busy=true;
                try {
                    if(!await (Task<bool>)Call("NativeUi","Confirm",page,"恢复备份？",title+"\n创建独立存档，不覆盖原进度。","恢复","CrewRestore")!)return;
                    if(!GodotObject.IsInstanceValid(page)||!page.IsVisibleInTree()||Catalog.RootPath!=c.RootPath)return;
                    Call("RunStorage","RequireIdle");Call("RunStorage","ValidateEnvironment",item);
                    Restore(c,item,Settings.PlayerId);tabs.CurrentTab=0;
                }catch(Exception ex){Guard(()=>Notice(menu,ex.GetBaseException().Message));}finally{busy=false;}
            });
        }
        return;
        }
        if(tab==0)entries=c.Inspect().Select(i=>i.Entry).OfType<RunEntry>().Where(e=>e.Owner==Settings.PlayerId).OrderByDescending(e=>e.SavedAt).ToList();
        if(entries.Count==0)Text("尚无可用的多人存档。");
        foreach(var e in entries) {
            Text($"{e.Name}   ·   {e.PlayerCount} 人   ·   当前第 {e.Act} 幕 {e.Floor} 层");
            if(tab==0){
                var commands=new HBoxContainer();body.AddChild(commands);
                Button(commands,"Resume","继续对局",()=>{if(!busy)try{Call("RunStorage","RequireIdle");launch(e);page.QueueFree();}catch(Exception ex){Notice(menu,ex.GetBaseException().Message);}});
                Button(commands,"Save","备份并收藏",()=>Keep(e,e));continue;
            }
            var past=Floors(c,e).Where(x=>x.Revision!=e.Revision).ToList();
            if(past.Count==0)Text("尚无更早楼层。");
            foreach(var old in past) {
                var title=$"{old.Act} 幕 {old.Floor} 层   {old.SavedAt.ToLocalTime():MM-dd HH:mm}";
                var row=new HBoxContainer();body.AddChild(row);
                Button(row,"Keep","☆ 收藏此层",()=>Keep(e,old));
                Button(row,"Point"+old.Revision,title,async ()=>{
                    if(busy)return;busy=true;
                    try {
                        if(!await (Task<bool>)Call("NativeUi","Confirm",page,"从此层重建？",title+"\n将新建副本，保留当前进度。","新建并开房","CrewBranch")!)return;
                        if(!GodotObject.IsInstanceValid(page)||!page.IsVisibleInTree()||Active||Catalog.RootPath!=c.RootPath||Settings.PlayerId!=e.Owner)return;
                        Call("RunStorage","RequireIdle");
                        Call("RunStorage","ValidateEnvironment",old);
                        if(Call("LanSession","GetHostBlockReason") is string reason)throw new IOException(reason);
                        var fork=Branch(c,e,old.Revision);launch(fork);page.QueueFree();
                    } catch(Exception ex){Guard(()=>Notice(menu,ex.GetBaseException().Message));} finally{busy=false;}
                });
            }
        }
        }
        tabs.TabChanged+=_=>Refresh();Refresh();
    }
}
