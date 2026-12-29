using Godot;
using System.Text.Json;
using System.Security.Cryptography;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
namespace LanCrew;
public static partial class Plugin
{
    internal static void PreserveKey(RunCatalog __instance,ref RunEntry __0) {
        if(__0.Kind!=RunKind.Lan || !Guid.TryParseExact(__0.Id,"N",out _) ||
           !File.Exists(Path.Combine(__instance.RootPath,__0.Id,"manifest.json")))return;
        var previous=__instance.Read(__0.Id);
        if(previous.SourceKey.Length==0)return; // Legacy catalog without a source identity.
        if(Source(previous)!=Source(__0))throw new InvalidDataException("对局来源不一致，已停止写入。");
        if(previous.SourceKey.StartsWith(Prefix,StringComparison.Ordinal))__0=__0 with {SourceKey=previous.SourceKey};
    }
    internal static bool MatchBranch(RunEntry __1,string __2,ref bool __result) {
        if(__1.Kind!=RunKind.Lan)return true;
        var active=Prop<RunEntry?>("SaveLibrary","ActiveEntry");
        if(active==null || !active.SourceKey.StartsWith(Prefix,StringComparison.Ordinal) || Source(active)!=__2)return true;
        __result=__1.Id==active.Id && __1.SourceKey==active.SourceKey;
        return false;
    }
    static void Backup(RunCatalog c,RunEntry parent,string reason="回溯") {
        var bytes=SaveBrowse.ReadCheckedPayload(c,parent);
        ValidateSnapshot(parent,bytes);
        var vault=Vault(c);
        var source=Source(parent);
        bool Matches(RunEntry candidate) {
            if(candidate.Owner!=parent.Owner || candidate.PayloadHash!=parent.PayloadHash ||
               string.IsNullOrEmpty(candidate.SourceKey) || Source(candidate)!=source ||
               !RunCatalog.SameEnvironment(candidate,parent))return false;
            var data=SaveBrowse.ReadCheckedPayload(vault,candidate);
            if(!data.AsSpan().SequenceEqual(bytes))return false;
            // A valid payload hash does not authenticate the guest slots in the manifest.
            ValidateSnapshot(candidate,data);
            return true;
        }
        bool Reusable(RunEntry candidate) {
            try{return Matches(candidate);}
            catch(Exception ex) when(ex is IOException or InvalidDataException or JsonException or InvalidOperationException or UnauthorizedAccessException){return false;}
        }
        var owned=InspectCatalog(vault).Select(i=>i.Entry).OfType<RunEntry>().Where(e=>e.Owner==parent.Owner);
        // Deduplicate all automatic content, not only the latest/revision-named copy.
        // Favorites and manual copies are independent: never borrow their retention policy.
        var reusable=owned.Where(e=>Automatic(vault,e) && e.PayloadHash==parent.PayloadHash)
            .OrderByDescending(e=>e.SavedAt).FirstOrDefault(Reusable);
        if(reusable!=null) {
            Guard(()=>TrimVault(vault,reusable));
            return;
        }
        var id=parent.Revision;
        if(vault.IsRetired(id,"") || Path.Exists(Path.Combine(vault.RootPath,id))){
            // Commit treats a directory without a manifest as writable. Preserve all its revisions.
            do{id=Guid.NewGuid().ToString("N");}
            while(vault.IsRetired(id,"") || Path.Exists(Path.Combine(vault.RootPath,id)));
        }
        // Reserve without merging into a directory that appeared after inspection.
        var staging=Directory.CreateDirectory(Path.Combine(vault.RootPath,".reserve-"+Guid.NewGuid().ToString("N")));
        try{Directory.Move(staging.FullName,Path.Combine(vault.RootPath,id));}
        catch{staging.Delete();throw;}
        vault.Commit(parent with {Id=id,SourceKey=Prefix+id+":"+source,Name="自动 · "+reason},bytes);
        var saved=vault.Read(id);
        if(!Matches(saved))throw new IOException("备份校验失败。");
        Guard(()=>TrimVault(vault,saved));
    }
    internal static bool Pin(RunCatalog catalog,RunEntry entry,ref string[] pinned) {
        if(entry.Kind!=RunKind.Lan)return true;
        try {
            var keep=new HashSet<string>(pinned,StringComparer.OrdinalIgnoreCase);
            foreach(var point in ScanFloors(catalog,entry,keep))keep.Add(point.Revision);
            pinned=keep.ToArray();
            return true;
        }
        catch(Exception ex){Console.Error.WriteLine("[LanCrew] 楼层保护检查未完成，跳过清理。"+ex.Message);return false;}
    }
    // Recheck the bytes on every scan, even if size and mtime did not change.
    static readonly Dictionary<string,RunEntry> summaries=new();
    static readonly Queue<string> summaryOrder=new();
    static RunEntry? ReadSummary(string path){
        var data=ReadSyncJson(path);
        if(data.Length>65536)return RunCatalog.ParseMetadata(data);
        var hash=Convert.ToHexString(SHA256.HashData(data));
        lock(summaries)if(summaries.TryGetValue(hash,out var found))return found;
        var entry=RunCatalog.ParseMetadata(data);
        if(entry!=null)lock(summaries){
            if(summaries.TryAdd(hash,entry))summaryOrder.Enqueue(hash);
            if(summaryOrder.Count>32)summaries.Remove(summaryOrder.Dequeue());
        }
        return entry;
    }
    static IEnumerable<RunEntry> Floors(RunCatalog c,RunEntry current) => ScanFloors(c,current,null);
    static IEnumerable<RunEntry> ScanFloors(RunCatalog c,RunEntry current,HashSet<string>? uncertain) {
        if(!RunCatalog.SameRevision(c.Read(current.Id),current))throw new IOException("存档已更新。");
        var list=new List<RunEntry>();
        var ids=current.Slots.Select(s=>s.NativeId).Order().ToArray();
        foreach(var path in Directory.EnumerateDirectories(Root(c,current))) {
            if(!Guid.TryParseExact(Path.GetFileName(path),"N",out _))continue;
            try {
                var summary=Plain(Path.Combine(Plain(path),"summary.json"));
                if(new FileInfo(summary).Length>4194304){uncertain?.Add(Path.GetFileName(path));continue;}
                var e=ReadSummary(summary);
                if(e!=null && e.Kind==RunKind.Lan && e.Id==current.Id && e.Revision==Path.GetFileName(path) && e.Owner==current.Owner && e.SourceKey==current.SourceKey && e.GameVersion==current.GameVersion && e.PlayerCount==current.PlayerCount && e.Slots.Select(s=>s.NativeId).Order().SequenceEqual(ids))list.Add(e);
                else uncertain?.Add(Path.GetFileName(path));
            } catch(Exception ex){uncertain?.Add(Path.GetFileName(path));Console.Error.WriteLine("[LanCrew] Skipping revision: "+ex.Message);}
        }
        return list.OrderByDescending(e=>e.SavedAt).DistinctBy(e=>(e.Act,e.Floor)).Take(12);
    }
    // A separate, favorited payload survives native-save pruning and automatic backup rotation.
    // Keep it after completion too: a late peer failure may arrive after another native save.
    internal static RunEntry PreserveReloadPoint(RunCatalog c,RunEntry point) {
        var copy=ManualBackup(c,point,point);
        return Vault(c).Rename(copy.Id,"SL 恢复点");
    }
    static RunEntry ManualBackup(RunCatalog c,RunEntry parent,RunEntry point) {
        var bytes=point.Revision==parent.Revision?SaveBrowse.ReadCheckedPayload(c,parent):ReadPoint(c,parent,point);
        if(point.Revision==parent.Revision && !RunCatalog.SameRevision(point,parent))throw new IOException("存档已变化。");
        ValidateSnapshot(point,bytes);
        var v=Vault(c);
        var id=Guid.NewGuid().ToString("N");
        var saved=v.Commit(point with {Id=id,Name="手动备份",SourceKey=Prefix+id+":"+Source(point)},bytes);
        if(!v.ReadPayload(saved).AsSpan().SequenceEqual(bytes))throw new IOException("备份校验失败");
        Toggle(v,saved);
        return saved;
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
        if(!RunCatalog.SameRevision(c.Read(parent.Id),parent)||!Guid.TryParseExact(e.Revision,"N",out _))throw new IOException("存档已变化");
        var folder=Plain(Path.Combine(Root(c,parent),e.Revision));
        if(ReadSummary(Plain(Path.Combine(folder,"summary.json"))) is not {} current || !RunCatalog.SameRevision(current,e))
            throw new IOException("楼层存档已变化，请刷新列表。");
        var file=Plain(Path.Combine(folder,"native-run.save"));
        if(new FileInfo(file).Length is <=0 or >16777216)throw new IOException("存档大小异常。");
        var data=File.ReadAllBytes(file);
        if(Convert.ToHexString(SHA256.HashData(data))!=e.PayloadHash)throw new IOException("楼层存档校验未通过。");
        if(string.IsNullOrEmpty(Source(e)))throw new IOException("旧存档缺少对局标识，无法安全回溯。");
        return data;
    }
    sealed record HistoryRow(RunEntry Entry,RunEntry[] Past,bool Starred,bool Auto,Outcome State,SavePreview? Preview=null,string? Error=null);
    static HistoryRow[] ScanHistory(RunCatalog c,ulong owner,int tab,CancellationToken token,string? directory){
        token.ThrowIfCancellationRequested();
        var rows=new List<HistoryRow>();
        var items=InspectBrowseCatalog(c);
        foreach(var e in items.Select(i=>i.Entry).OfType<RunEntry>().Where(e=>e.Owner==owner).OrderByDescending(e=>e.SavedAt)){
            token.ThrowIfCancellationRequested();
            var state=tab is 0 or 4 ? StatusOf(c,e,directory,items) : Outcome.Open;
            if((tab==4)!=(state!=Outcome.Open))continue;
            bool star=tab is 2 or 3 && Favorite(c,e);
            rows.Add(new(e,[],star,tab is 2 or 3 && !star && IsAutoEntry(e),state));
        }
        return rows.ToArray();
    }
    static SavePage<HistoryRow> PageHistory(RunCatalog c,HistoryRow[] rows,int tab,SaveFilter filter,int index,CancellationToken token,string? expanded){
        var page=SaveBrowse.Page(rows.Where(r=>filter.Matches(r.Entry) && (tab is not (2 or 3) || r.Starred==(tab==3))),index);
        return page with {Items=page.Items.Select(row=>{
            token.ThrowIfCancellationRequested();
            try{return row with {Preview=SaveBrowse.Preview(c,row.Entry),Past=tab==1&&row.Entry.Id==expanded?Floors(c,row.Entry).Where(p=>p.Revision!=row.Entry.Revision).ToArray():[]};}
            catch(Exception ex) when(ex is IOException or InvalidDataException or JsonException or InvalidOperationException or UnauthorizedAccessException){return row with {Error=ex.Message};}
        }).ToArray()};
    }
    sealed record SaveIssue(string Library,string Id,string Error);
    static SaveIssue[] ScanIssues(RunCatalog c,RunCatalog v,ulong owner,CancellationToken token){
        var issues=new List<SaveIssue>();
        foreach(var (db,label) in new[]{(c,"对局库"),(v,"备份库")})foreach(var item in InspectBrowseCatalog(db)){
            token.ThrowIfCancellationRequested();
            if(item.Entry is {} e){
                if(e.Owner!=owner)continue;
                try{SaveBrowse.Preview(db,e);}
                catch(Exception ex) when(ex is IOException or InvalidDataException or JsonException or InvalidOperationException or UnauthorizedAccessException){issues.Add(new(label,item.Id,ex.Message));}
            }else issues.Add(new(label,item.Id,item.Error??"索引无法读取"));
        }
        return issues.ToArray();
    }
    static readonly SemaphoreSlim historyScan=new(1,1);
    static async Task<T> ScanAsync<T>(Func<T> work,CancellationToken token){
        await historyScan.WaitAsync(token).ConfigureAwait(false);
        try{return await Task.Run(work,token).ConfigureAwait(false);}
        finally{historyScan.Release();}
    }
    static void History(Control menu,Func<RunEntry,Task> launch) {
        if(menu.HasNode("CrewHistory") || Active)return;
        Call("RunStorage","RequireIdle");
        var c=Catalog;
        var v=Vault(c);
        var page=new Sts2LanCoop.Mod.NativePage{Name="CrewHistory",Heading="存档管理"};
        page.CloseRequested=page.QueueFree;menu.AddChild(page);
        var container=page.Body;
        var tabs=new TabBar();container.AddChild(tabs);
        StyleTabs(tabs);
        foreach(var (name,icon) in new[]{("最近对局","book-open"),("楼层回溯","layers"),("备份库","archive"),("收藏","star"),("已结束","shield-check"),("检查与修复","shield-check")}){
            var index=tabs.TabCount;
            tabs.AddTab(name);
            BindIcon(tabs,icon,(bar,texture)=>bar.SetTabIcon(index,texture));
        }
        bool busy=false;
        var filter=new SaveFilter();int pageIndex=0;string? expandedFloor=null;HistoryRow[]? inventory=null;SaveIssue[]? issues=null;
        var filters=new VBoxContainer();container.AddChild(filters);
        var body=new VBoxContainer();container.AddChild(body);body.AddThemeConstantOverride("separation",12);
        Button(page.Footer,"Back","返回大厅",page.QueueFree);
        Button(page.Footer,"ManageFiles","角色详情与存档维护",()=>{
            page.QueueFree();Sts2LanCoop.Mod.SaveBrowser.Open(menu,false);
        });
        tabs.GrabFocus();
        void Text(string s)=>Call("NativeUi","Label",body,s,24,false);
        CancellationTokenSource? pending=null;
        SaveBrowseUi.Filters(filters,value=>{if(busy)return;filter=value;pageIndex=0;_=LoadRows(false);},message=>Notice(page,message));
        bool Open()=>GodotObject.IsInstanceValid(page)&&page.IsInsideTree()&&!page.IsQueuedForDeletion();
        void ClearRows(){foreach(var child in body.GetChildren()){body.RemoveChild(child);child.QueueFree();}}
        void Refresh()=>_=LoadRows();
        void MovePage(int index){if(busy)return;pageIndex=index;_=LoadRows(false);}
        async Task LoadRows(bool rescan=true){
            if(!Open())return;
            pending?.Cancel();
            using var request=new CancellationTokenSource();pending=request;
            try{
                var tab=tabs.CurrentTab;var owner=Settings.PlayerId;var query=filter;var requestedPage=pageIndex;var expanded=expandedFloor;
                ClearRows();Text("正在读取存档…");
                var directory=tab is 0 or 4?HistoryDirectory(c):null;
                var db=tab is 2 or 3?v:c;
                if(tab==5){
                    var found=issues;
                    if(rescan||found==null)found=await ScanAsync(()=>ScanIssues(c,v,owner,request.Token),request.Token);
                    if(request.IsCancellationRequested||!Open())return;
                    if(Active||Catalog.RootPath!=c.RootPath||Settings.PlayerId!=owner){ClearRows();Text("对局或身份已变化，请重新打开。");return;}
                    issues=found;ClearRows();
                    Text("检查只读，不自动修补或删除。损坏项不受筛选条件隐藏；无法读取身份的项也会显示。");
                    var slice=SaveBrowse.Page(found,pageIndex);pageIndex=slice.Index;
                    SaveBrowseUi.Pager(body,pageIndex,slice.Total,MovePage);
                    if(found.Length==0)Text("未发现索引、载荷校验或 JSON 结构错误；不代表已验证全部模组扩展。");
                    foreach(var item in slice.Items){
                        var row=EntryRow(body,"shield-check",item.Library+" · "+item.Id[..8],"读取异常 · "+item.Error);
                        Tool(row,"安全修复引导","book-open",()=>SaveBrowseUi.Repair(page,item.Error));
                    }
                    Call("NativeUi","FocusLoop",page);return;
                }
                var rows=inventory;
                if(rescan||rows==null)rows=await ScanAsync(()=>ScanHistory(db,owner,tab,request.Token,directory),request.Token);
                if(request.IsCancellationRequested||!Open())return;
                var visible=await ScanAsync(()=>PageHistory(db,rows,tab,query,requestedPage,request.Token,expanded),request.Token);
                if(request.IsCancellationRequested||!Open())return;
                ClearRows();
                if(Active||Catalog.RootPath!=c.RootPath||Settings.PlayerId!=owner){Text("对局或身份已变化，请重新打开。");return;}
                inventory=rows;pageIndex=visible.Index;
                SaveBrowseUi.Pager(body,pageIndex,visible.Total,MovePage);
                Text("读取异常的记录可在「检查与修复」查看；分页只构建本页条目。");
                Render(tab,visible.Items);Call("NativeUi","FocusLoop",page);
            }catch(Exception ex){
                if(!request.IsCancellationRequested&&Open())Guard(()=>{ClearRows();Text("无法显示列表："+ex.GetBaseException().Message);new UiAction(body,"安全修复引导",()=>SaveBrowseUi.Repair(page,ex.GetBaseException().Message));});
            }finally{if(pending==request)pending=null;}
        }
        void Keep(RunEntry parent,RunEntry point) {
            if(busy)return;
            try {
                Call("RunStorage","RequireIdle");
                if(Catalog.RootPath!=c.RootPath||Settings.PlayerId!=point.Owner)throw new IOException("存档身份已变化");
                ManualBackup(c,parent,point);tabs.CurrentTab=3;
            }catch(Exception ex){Notice(menu,ex.GetBaseException().Message);}
        }
        async Task ChangeOutcome(RunEntry e,bool reopen){
            if(busy)return;
            busy=true;
            try{
                var action=reopen?"恢复到最近对局":"标记已结束";
                if(!await Ask(page,action+"？",e.Name+"\n"+(reopen?"本局将重新列入续玩和重建候选。":"本局不再提示恢复，可在「已结束」中撤销。存档和楼层均保留。"),action))return;
                if(!Open()||!page.IsVisibleInTree()||Catalog.RootPath!=c.RootPath||Active)return;
                Call("RunStorage","RequireIdle");
                if(!reopen)RequireOpen(c,e);
                SetOutcome(c,e,reopen?Outcome.Open:Outcome.Manual);
                Refresh();
            }catch(Exception ex){Guard(()=>Notice(menu,ex.GetBaseException().Message));}finally{busy=false;}
        }
        async Task Organize(HistoryRow[] rows,bool reopen){
            if(busy)return;busy=true;
            try{
                Call("RunStorage","RequireIdle");
                var entries=rows.Where(r=>r.Error==null).Select(r=>r.Entry).ToArray();
                var batch=PrepareOutcomeBatch(c,entries,reopen);
                var action=reopen?"本页恢复到最近对局":"本页标记已结束";
                var names=string.Join("\n",entries.Select(e=>$"{e.Name} · {e.Id[..8]} · {e.Act}幕{e.Floor}层"));
                if(!await Ask(page,action+"？",names+"\n仅处理上述 "+entries.Length+" 项，不删除文件。误选可用「撤销最近批量整理」还原。未确认结算仍默认保护。",action))return;
                if(!Open()||!page.IsVisibleInTree())return;
                Call("RunStorage","RequireIdle");ApplyOutcomeBatch(c,batch);Refresh();
            }catch(Exception ex){Guard(()=>Notice(page,ex.GetBaseException().Message+"\n若已部分完成，可使用撤销最近批量整理；原档保留。"));}finally{busy=false;}
        }
        async Task UndoBatch(){
            if(busy)return;busy=true;
            try{
                var id=LastOutcomeBatch(c);if(id==null){Notice(page,"暂无可撤销的批量整理。");return;}
                if(!await Ask(page,"撤销最近批量整理？","仅恢复仍带本批次归属的结束标记（包括原来没有标记的状态）。独立修改的标记保留；归属项的存档若已改变则停止。","撤销"))return;
                if(!Open()||!page.IsVisibleInTree())return;
                Call("RunStorage","RequireIdle");UndoOutcomeBatch(c,id);Refresh();
            }catch(Exception ex){Guard(()=>Notice(page,ex.GetBaseException().Message));}finally{busy=false;}
        }
        Button(page.Footer,"RefreshSaves","刷新",()=>{if(!busy)Refresh();});
        Button(page.Footer,"UndoBatch","撤销最近批量整理",()=>_=UndoBatch());
        void Render(int tab,HistoryRow[] rows){
        if(tab is 0 or 4 && rows.Any(r=>r.Error==null))new UiAction(body,tab==4?"本页恢复到最近对局":"本页标记已结束",()=>_=Organize(rows,tab==4));
        if(tab is 2 or 3){
        Text($"自动备份 {inventory?.Count(x=>x.Auto)}/{AutoLimit}   ·   收藏 {inventory?.Count(x=>x.Starred)}");
        if(rows.Length==0)Text(tab==3?"暂无匹配收藏":"暂无匹配的未收藏备份");
        foreach(var data in rows) {
            var item=data.Entry;
            var title=$"{item.Act}幕 {item.Floor}层 · {item.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
            var row=EntryRow(body,tab==3?"star":"archive",item.Name,title+"   ·   "+item.PlayerCount+" 人\n"+(data.Preview?.Text??"读取异常："+data.Error));
            if(data.Error!=null){Tool(row,"安全修复引导","book-open",()=>SaveBrowseUi.Repair(page,data.Error));continue;}
            Tool(row,tab==3?"取消收藏":"收藏","star",()=>{
                if(!busy)try{Toggle(v,item);Refresh();}catch(Exception ex){Notice(menu,ex.Message);}
            });
            if(tab==2)Tool(row,"删除","trash-2",async ()=>{
                if(busy)return;busy=true;
                try{
                    if(!await Ask(page,"删除此备份？",item.Name+" · "+title+"\n仅删除此备份，操作不可撤销。","删除"))return;
                    if(!GodotObject.IsInstanceValid(page)||!page.IsVisibleInTree()||Catalog.RootPath!=c.RootPath)return;
                    Call("RunStorage","RequireIdle");DeleteBackup(c,item,Settings.PlayerId);Refresh();
                }catch(Exception ex){Guard(()=>Notice(menu,ex.GetBaseException().Message));}finally{busy=false;}
            },"danger");
            Tool(row,"恢复副本","history",async ()=>{
                if(busy)return;busy=true;
                try {
                    if(!await (Task<bool>)Call("NativeUi","Confirm",page,"恢复备份？",title+"\n创建独立存档，不覆盖原进度。","恢复","CrewRestore")!)return;
                    if(!GodotObject.IsInstanceValid(page)||!page.IsVisibleInTree()||Catalog.RootPath!=c.RootPath)return;
                    Call("RunStorage","RequireIdle");Call("RunStorage","ValidateEnvironment",item);
                    Restore(c,item,Settings.PlayerId);tabs.CurrentTab=0;
                }catch(Exception ex){Guard(()=>Notice(menu,ex.GetBaseException().Message));}finally{busy=false;}
            },"go");
        }
        return;
        }
        if(tab==4)Text("已结束对局保留原档和楼层。恢复到最近对局后可继续或重建。");
        if(rows.Length==0)Text(tab==4?"暂无已结束对局。":"尚无可用的多人存档。");
        foreach(var data in rows) {
            var e=data.Entry;
            if(data.Error!=null){
                var broken=EntryRow(body,"shield-check",e.Name,"读取异常 · "+data.Error);
                Tool(broken,"安全修复引导","book-open",()=>SaveBrowseUi.Repair(page,data.Error));continue;
            }
            if(tab==4){
                var label=data.State switch {Outcome.Victory=>"胜利",Outcome.Defeat=>"失败后保留",Outcome.Abandoned=>"已放弃",_=>"手动标记"};
                var archived=EntryRow(body,"shield-check",e.Name,$"{label} · 第 {e.Act} 幕 {e.Floor} 层 · {e.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}\n{data.Preview?.Text}");
                Tool(archived,"恢复到最近对局","history",()=>_=ChangeOutcome(e,true),"go");
                continue;
            }
            var commands=EntryRow(body,"book-open",e.Name,$"第 {e.Act} 幕   ·   第 {e.Floor} 层   ·   {e.PlayerCount} 人   ·   {e.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}\n{data.Preview?.Text}");
            if(tab==0){
                Tool(commands,"继续对局","play",async ()=>{
                    if(busy)return;busy=true;
                    try{Call("RunStorage","RequireIdle");RequireOpen(c,e);await launch(e);page.QueueFree();}
                    catch(OperationCanceledException){}catch(Exception ex){Notice(menu,ex.GetBaseException().Message);}
                    finally{busy=false;}
                },"go");
                Tool(commands,"备份并收藏","bookmark",()=>Keep(e,e),"gold");
                Tool(commands,"标记已结束","shield-check",()=>_=ChangeOutcome(e,false));continue;
            }
            Tool(commands,expandedFloor==e.Id?"收起楼层":"展开楼层","layers",()=>{if(busy)return;expandedFloor=expandedFloor==e.Id?null:e.Id;_=LoadRows(false);});
            if(expandedFloor!=e.Id)continue;
            var past=data.Past;
            if(past.Length==0)Text("尚无更早楼层。");
            foreach(var old in past) {
                var title=$"{old.Act} 幕 {old.Floor} 层   {old.SavedAt.ToLocalTime():MM-dd HH:mm}";
                var row=EntryRow(body,"layers",$"第 {old.Act} 幕   ·   第 {old.Floor} 层",old.SavedAt.ToLocalTime().ToString("MM-dd HH:mm:ss"));
                Tool(row,"收藏此层","star",()=>Keep(e,old),"gold");
                Tool(row,"回到此层","history",async ()=>{
                    if(busy)return;busy=true;
                    try {
                        if(!await (Task<bool>)Call("NativeUi","Confirm",page,"从此层重建？",title+"\n将新建副本，保留当前进度。","新建并开房","CrewBranch")!)return;
                        if(!GodotObject.IsInstanceValid(page)||!page.IsVisibleInTree()||Active||Catalog.RootPath!=c.RootPath||Settings.PlayerId!=e.Owner)return;
                        Call("RunStorage","RequireIdle");
                        Call("RunStorage","ValidateEnvironment",old);
                        if(Call("LanSession","GetHostBlockReason") is string reason)throw new IOException(reason);
                        var fork=Branch(c,e,old.Revision);await launch(fork);page.QueueFree();
                    } catch(OperationCanceledException){}catch(Exception ex){Guard(()=>Notice(menu,ex.GetBaseException().Message));} finally{busy=false;}
                },"go");
            }
        }
        }
        void Changed(long tab){expandedFloor=null;pageIndex=0;inventory=null;issues=null;Refresh();}
        tabs.TabChanged+=Changed;
        page.TreeExiting+=()=>{
            pending?.Cancel();
            if(GodotObject.IsInstanceValid(tabs))tabs.TabChanged-=Changed;
        };
        Refresh();
    }
}
