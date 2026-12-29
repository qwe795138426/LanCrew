using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

internal static class SaveBrowser
{
    public static void Open(Control parent, bool solo)
    {
        if (solo || parent is not NMultiplayerSubmenu menu || parent.HasNode("RunSaveBrowser")) return;
        var workingConflict = false;
        string? recoveryError=null;
        try { RunStorage.Recover(); }
        catch (Exception ex) { recoveryError=ex.Message; }
        try { workingConflict = RunStorage.Lease.HasConflict(); }
        catch (Exception ex) { NativeUi.Notice(parent, "工作槽记录无法读取", ex.Message); }
        var page = new NativePage { Name = "RunSaveBrowser", Heading = "继续多人对局" };
        parent.AddChild(page); page.CloseRequested = page.QueueFree;
        var filter=new SaveFilter();int pageIndex=0;
        CatalogItem[]? inventory=null;
        CancellationTokenSource? pending=null;long selection=0;
        bool Open()=>GodotObject.IsInstanceValid(page)&&page.IsInsideTree()&&!page.IsQueuedForDeletion();
        var columns = new HBoxContainer(); page.Body.AddChild(columns); columns.AddThemeConstantOverride("separation", 32);
        var list = new VBoxContainer { CustomMinimumSize = new Vector2(430, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var details = new VBoxContainer { CustomMinimumSize = new Vector2(580, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        list.AddThemeConstantOverride("separation",10);details.AddThemeConstantOverride("separation",12);
        columns.AddChild(list); columns.AddChild(details);
        var catalog = SaveLibrary.Catalog;
        CatalogItem? selected = null;
        var status=page.Status;status.Visible=true;
        var owner=LanSession.Settings.PlayerId;
        bool Current()=>Open()&&SaveLibrary.Catalog.RootPath==catalog.RootPath&&LanSession.Settings.PlayerId==owner;
        SaveBrowseUi.Filters(page.Body,value=>{if(page.Busy)return;filter=value;pageIndex=0;Render();},message=>status.Text=message);
        page.Body.MoveChild(columns,page.Body.GetChildCount()-1);
        page.TreeExiting+=()=>{pending?.Cancel();selection++;};
        status.Text=recoveryError??"此处可改名或删除存档。归档、回溯与恢复请使用存档管理。";
        if(recoveryError!=null)new UiAction(page.Footer,"安全修复引导",()=>SaveBrowseUi.Repair(page,recoveryError));
        void Clear(Node node) { foreach (var child in node.GetChildren()) { node.RemoveChild(child); child.QueueFree(); } }
        async Task Show(CatalogItem item)
        {
            var version=++selection;selected=null;Clear(details);
            if(item.Entry is not {} entry){
                NativeUi.Label(details,"存档读取失败："+item.Error,24);
                new UiAction(details,"安全修复引导",()=>SaveBrowseUi.Repair(page,item.Error??"索引无法读取"));
                NativeUi.FocusLoop(page);return;
            }
            NativeUi.Label(details,"正在校验本项预览…");
            SavePreview preview;
            try{preview=await Task.Run(()=>SaveBrowse.Preview(catalog,entry));}
            catch(Exception ex){
                if(!Current()||version!=selection)return;
                Clear(details);NativeUi.Label(details,"读取异常："+ex.Message);
                new UiAction(details,"安全修复引导",()=>SaveBrowseUi.Repair(page,ex.Message));NativeUi.FocusLoop(page);return;
            }
            if(!Current()||version!=selection)return;
            selected=item;Clear(details);
            {
                NativeUi.Label(details, entry.Name, 34, true);
                NativeUi.Label(details, $"第{entry.Act}幕 / 第{entry.Floor}层 · {entry.PlayerCount}人\n{entry.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}\n游戏版本：{entry.GameVersion}");
                NativeUi.Label(details,preview.Text,22);
                foreach (var slot in entry.Slots)
                {
                    NativeUi.Label(details, $"{slot.CharacterTitle} · HP {slot.Hp}/{slot.MaxHp} · 金币 {slot.Gold}", 26, true);
                    string Pretty(IEnumerable<string> values) => ItemPreview.Format(values, slot.Titles);
                    NativeUi.Label(details, $"卡组（{slot.Deck.Count}）：{Pretty(slot.Deck)}\n遗物：{Pretty(slot.Relics)}\n药水：{Pretty(slot.Potions)}", 20);
                }
                var rename = NativeUi.Input(details, entry.Name, 40);
                new UiAction(details, "保存名称", () =>
                {
                    try { if(!Current()||page.Busy)return; RunStorage.RequireIdle(); SaveLibrary.Rename(entry.Id, rename.Text); Refresh(entry.Id);status.Text="";LanCrew.Plugin.Toast(page,"存档名称已更新。"); }
                    catch (Exception ex) { status.Text = ex.Message; }
                });
            }
            new UiAction(details, "删除存档", () => _ = Delete(item));
            NativeUi.FocusLoop(page);
        }
        async Task Delete(CatalogItem item)
        {
            if (page.Busy) return;
            page.Busy = true;
            try
            {
                var title = item.Entry?.Name ?? item.Id;
                var summary = item.Entry is { } e ? $"\n第{e.Act}幕 / 第{e.Floor}层 · {e.SavedAt.ToLocalTime():MM-dd HH:mm}" : "\n索引损坏，仅清理该存档目录。";
                if (!await NativeUi.Confirm(page, "删除存档", $"删除「{title}」？{summary}\n此操作删除本局续玩存档及其历史修订，不能撤销。", "删除")) return;
                if(!Current()||!page.IsVisibleInTree())return;
                SaveLibrary.Delete(item.Id, item.Entry?.Revision);
                Refresh(); status.Text="";LanCrew.Plugin.Toast(page,"存档已删除。");
            }
            catch (Exception ex) { status.Text = "清理未完成，可重试：" + ex.Message; }
            finally { if (GodotObject.IsInstanceValid(page)) page.Busy = false; }
        }
        async Task ResolveConflict()
        {
            if (page.Busy) return;
            page.Busy = true;
            try
            {
                if (!await NativeUi.Confirm(page, "处理工作档冲突", "先完整备份当前多人主档、备份档和保护记录，再恢复LAN借用前的工作槽。\n已归档对局和其他存档不删除。未知附加数据保留在冲突备份中，不会自动导入。\n请先停止其他游戏进程，避免同时改写。", "备份并恢复")) return;
                if(!Current()||!page.IsVisibleInTree())return;
                var location = RunStorage.ResolveWorkingConflict();
                page.QueueFree();
                NativeUi.Notice(parent, "工作槽已恢复", "完整副本已保存到：\n" + location + "\n请重新打开继续对局选择存档。");
            }
            catch (Exception ex) { status.Text = "恢复未完成，现有文件保留：" + ex.Message; }
            finally { if (GodotObject.IsInstanceValid(page)) page.Busy = false; }
        }
        void Refresh(string? id = null)=>_=Load(id);
        async Task Load(string? id){
            pending?.Cancel();using var request=new CancellationTokenSource();pending=request;
            selected=null;selection++;Clear(list);Clear(details);NativeUi.Label(list,"正在读取存档…");
            try{
                var scan=LanCrew.Plugin.BrowserScan(catalog);
                var found=await Task.Run(()=>scan().OrderByDescending(i=>i.Entry?.SavedAt).ToArray(),request.Token);
                if(request.IsCancellationRequested||!Current())return;
                inventory=found;
                if(id!=null){var at=Array.FindIndex(found.Where(i=>i.Entry==null||filter.Matches(i.Entry)).ToArray(),i=>i.Id==id);if(at>=0)pageIndex=at/SaveBrowse.PageSize;}
                Render(id);
            }catch(Exception ex){if(!request.IsCancellationRequested&&Open()){status.Text="列表未能读取，原件保留："+ex.Message;new UiAction(details,"安全修复引导",()=>SaveBrowseUi.Repair(page,ex.Message));}}
            finally{if(pending==request)pending=null;}
        }
        void Render(string? id=null){
            if(!Current()||inventory==null)return;
            Clear(list);Clear(details);selected=null;selection++;
            var slice=SaveBrowse.Page(inventory.Where(i=>i.Entry==null||filter.Matches(i.Entry)),pageIndex);pageIndex=slice.Index;
            SaveBrowseUi.Pager(list,pageIndex,slice.Total,index=>{if(page.Busy)return;pageIndex=index;Render();});
            NativeUi.Label(list,"多人存档",30,true);
            foreach(var item in slice.Items){
                var text=item.Entry is {} e?(e.Name.Length>18?e.Name[..18]+"…":e.Name):$"读取异常 · {item.Id[..8]}";
                new UiAction(list,text,()=>{if(!page.Busy)_=Show(item);});
                if(item.Entry is {} summary)NativeUi.Label(list,$"第{summary.Act}幕 / 第{summary.Floor}层 · {summary.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}",21);
            }
            if(slice.Total==0)NativeUi.Label(details,"暂无匹配存档；可重置筛选或开始新的冒险。");
            else _=Show(slice.Items.FirstOrDefault(i=>i.Id==id)??slice.Items[0]);
            NativeUi.FocusLoop(page);
        }
        new UiAction(page.Footer, "返回", page.QueueFree);
        new UiAction(page.Footer,"刷新",()=>{if(!page.Busy)Refresh();});
        if (workingConflict) new UiAction(page.Footer, "处理工作档冲突", () => _ = ResolveConflict());
        new UiAction(page.Footer, "继续此对局", () => _ = Continue());
        async Task Continue()
        {
            if (page.Busy || !Current() || selected?.Entry is not { } entry) return;
            page.Busy = true;
            try
            {
                LanCrew.Plugin.RequireOpen(catalog,entry);
                await LanSession.Host(menu, resume: entry); page.QueueFree();
            }
            catch (Exception ex) { if (GodotObject.IsInstanceValid(status)) status.Text = ex.Message; else ReloadUi.Notice(ex.Message); }
            finally { if (GodotObject.IsInstanceValid(page)) page.Busy = false; }
        }
        Refresh();
    }
}
