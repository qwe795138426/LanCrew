using Godot;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

namespace LanCrew;
public static partial class Plugin
{
    static Control Button(Node parent,string name,string title,Action click,string? glyph=null,string? tone=null,int size=23) {
        return new UiAction(parent,title,click,name,glyph,tone,size).Node;
    }
    static void Notice(Node owner,string msg) => Call("NativeUi","Notice",owner,"同行",msg);
    internal static void Menu(Control __0) => Guard(()=>{
        var holder=__0.GetNode<Control>("LanCards/CardLayout");
        if(holder.HasNode("Reopen"))return;
        Guard(LoadOptions);
        bool checkedMarker=false;
        void CheckMarker(){
            if(checkedMarker||!holder.IsVisibleInTree()||Active||dialog||ClientReturn.Opening)return;
            checkedMarker=true;_=Interrupted(__0);
        }
        var markerSignal=new TreeSignal(()=>{holder.VisibilityChanged+=CheckMarker;CheckMarker();},()=>holder.VisibilityChanged-=CheckMarker);
        holder.TreeEntered+=markerSignal.Attach;holder.TreeExiting+=markerSignal.Detach;markerSignal.Attach();
        async Task Launch(RunEntry entry) {
            if(Active || dialog || !__0.IsVisibleInTree())return;
            var c=Catalog;RequireCurrent(c,entry);
            if(Archived(c,entry))throw new IOException("本局已归档，请在「已结束」中恢复到最近对局。");
            await (Task)Call("LanSession","Host",__0,null,entry)!;
        }
        bool rebuilding=false;
        var reopen=Button(holder,"Reopen","继续上局",async ()=>{
            if(rebuilding||Active||dialog)return;
            rebuilding=true;
            using var stop=new CancellationTokenSource();
            void Cancel()=>stop.Cancel();
            holder.TreeExiting+=Cancel;
            try {
                Call("RunStorage","RequireIdle");
                var c=Catalog;var owner=Settings.PlayerId;var generation=session;var directory=HistoryDirectory(c);
                var last=await ScanAsync(()=>Candidates(c,owner,directory).FirstOrDefault(),stop.Token);
                if(stop.IsCancellationRequested||session!=generation||Active||dialog||Catalog.RootPath!=c.RootPath||Settings.PlayerId!=owner||
                   !GodotObject.IsInstanceValid(holder)||!holder.IsVisibleInTree()||holder.IsQueuedForDeletion()||
                   NativeUi.Top!=null)return;
                Call("RunStorage","RequireIdle");
                if(last==null)Toast(__0,"还没有可继续的房主存档。可在「存档管理 → 已结束」中找回已归档对局。");else await Launch(last);
            }catch(OperationCanceledException){}catch(Exception e){if(!stop.IsCancellationRequested)Guard(()=>Notice(__0,UiError.ForUser(e,"无法继续本局：请返回存档管理核对后重试；详情已写入日志。",detail=>UiError.Log("继续上局失败",detail))));}
            finally{rebuilding=false;if(GodotObject.IsInstanceValid(holder))holder.TreeExiting-=Cancel;}
        },"play","gold",22);
        var history=Button(holder,"History","存档管理 · 回溯与备份",()=>{
            try { History(__0,Launch); } catch(Exception e){Notice(__0,UiError.ForUser(e,"无法打开存档管理：请稍后重试；详情已写入日志。",detail=>UiError.Log("打开存档管理失败",detail)));}
        },"archive","plain",21);
        var diagnostics=Button(holder,"Diagnostics","网络诊断 / 模组检查",()=>OpenDiagnostics(__0),"signal","plain",21);
        reopen.Position=new Vector2(48,408);history.Position=new Vector2(430,408);diagnostics.Position=new Vector2(812,408);
        reopen.Size=history.Size=diagnostics.Size=new Vector2(359,58);
        async Task PreviewLatest(){
            using var stop=new CancellationTokenSource();
            void Cancel()=>stop.Cancel();
            holder.TreeExiting+=Cancel;
            try{
                var catalog=Catalog;var owner=Settings.PlayerId;
                var directory=HistoryDirectory(catalog);
                var entry=await ScanAsync(()=>Candidates(catalog,owner,directory).FirstOrDefault(),stop.Token);
                if(stop.IsCancellationRequested||!GodotObject.IsInstanceValid(holder)||!holder.IsInsideTree()||holder.IsQueuedForDeletion()||
                    Catalog.RootPath!=catalog.RootPath||Settings.PlayerId!=owner)return;
                holder.GetNode<Label>("ContinueLan").Text=entry==null?"最近对局  ·  暂无可续玩的保存点":$"最近对局    第 {entry.Act} 幕 · 第 {entry.Floor} 层    {entry.PlayerCount} 人    {entry.SavedAt.ToLocalTime():MM-dd HH:mm}    {entry.Name}";
            }catch(OperationCanceledException) when(stop.IsCancellationRequested){}
            catch(Exception ex){UiError.Log("刷新最近对局摘要失败",ex);}
            finally{if(GodotObject.IsInstanceValid(holder))holder.TreeExiting-=Cancel;}
        }
        void ChildClosed(Node node){if(node.Name=="CrewHistory"&&!Active&&!holder.IsQueuedForDeletion())_=PreviewLatest();}
        var historySignal=new TreeSignal(()=>__0.ChildExitingTree+=ChildClosed,()=>__0.ChildExitingTree-=ChildClosed);
        __0.TreeEntered+=historySignal.Attach;__0.TreeExiting+=historySignal.Detach;historySignal.Attach();
        _=PreviewLatest();
    });
}
