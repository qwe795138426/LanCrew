using Godot;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;
internal static class SaveBrowseUi
{
    internal static void Filters(Node parent,Action<SaveFilter> apply,Action<string> error)
    {
        NativeUi.Label(parent,"按本地日期（含首尾）、角色名称或标识、楼层筛选 · 留空不限",20);
        var row=new HBoxContainer();row.AddThemeConstantOverride("separation",10);parent.AddChild(row);
        LineEdit Field(string hint,int width,int max){
            var input=NativeUi.Input(row,"",max);input.PlaceholderText=hint;input.TooltipText=hint;
            input.AddThemeFontSizeOverride("font_size",20);input.CustomMinimumSize=new Vector2(width,54);input.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;return input;
        }
        var from=Field("起始 yyyy-MM-dd",208,10);var to=Field("结束 yyyy-MM-dd",208,10);
        var character=Field("角色",150,80);var min=Field("最低层",100,6);var max=Field("最高层",100,6);
        new UiAction(row,"筛选",()=>{
            try{apply(SaveFilter.Parse(from.Text,to.Text,character.Text,min.Text,max.Text));}catch(Exception ex){error(ex.Message);}
        });
        new UiAction(row,"重置",()=>{from.Text=to.Text=character.Text=min.Text=max.Text="";apply(new());});
    }
    internal static void Pager(Node parent,int index,int total,Action<int> move)
    {
        int pages=Math.Max(1,(total+SaveBrowse.PageSize-1)/SaveBrowse.PageSize);
        var row=new HBoxContainer();row.AddThemeConstantOverride("separation",10);parent.AddChild(row);
        new UiAction(row,"上一页",()=>move(index-1)){Disabled=index==0};
        NativeUi.Label(row,$"第 {index+1} / {pages} 页 · {total} 项 · 每页 {SaveBrowse.PageSize} 项",20).HorizontalAlignment=HorizontalAlignment.Center;
        new UiAction(row,"下一页",()=>move(index+1)){Disabled=index+1>=pages};
    }
    internal static void Repair(Node parent,string error)=>NativeUi.Notice(parent,"安全修复引导",error+"\n\n"+SaveBrowse.RepairGuide);
}
