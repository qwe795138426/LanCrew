using Godot;
namespace Sts2LanCoop.Mod;

internal static class NativeConfirmation
{
    internal static ConfirmationDialog Unlocks(bool enabled,string backupRoot)
    {
        var dialog=Details("原版 / 模组共用解锁进度",
            $"当前：{(enabled?"已开启":"未开启")}，仅处理当前账号的同编号存档栏。\n\n"+
                "合并原版角色、时间线、单人/多人进阶等级及图鉴发现记录，已有解锁取并集。\n"+
                "单人/多人进行中对局、战绩统计、成就、偏好和模组专属内容继续分开。\n"+
                "关闭其他游戏实例后操作。首次与每次有变更的写入均保留原文件备份。\n"+
                "确认后立即合并一次。自动共用仅限同行联机中读写进度时生效；单人游玩和启动时不自动同步。\n\n备份目录："+backupRoot);
        dialog.GetOkButton().Text=enabled?"立即合并一次":"备份并开启";
        dialog.GetCancelButton().Text="取消";
        if(enabled)LanCrew.Plugin.Paint(dialog.AddButton("关闭自动共用",false,"disable"),size:20);
        return dialog;
    }

    internal static ConfirmationDialog Details(string title,string text)
    {
        var dialog=new ConfirmationDialog{Title=title};
        LanCrew.Plugin.Paint(dialog.GetOkButton(),tone:"gold",size:20);
        LanCrew.Plugin.Paint(dialog.GetCancelButton(),size:20);
        var body=new VBoxContainer{Name="Details"};body.AddThemeConstantOverride("separation",12);dialog.AddChild(body);
        var details=new RichTextLabel{Text=text,BbcodeEnabled=false,SelectionEnabled=true,ScrollActive=true,SizeFlagsVertical=Control.SizeFlags.ExpandFill,AutowrapMode=TextServer.AutowrapMode.WordSmart};
        details.AddThemeStyleboxOverride("normal",LanCrew.Plugin.Plate(LanCrew.Plugin.Slate,LanCrew.Plugin.Seam,16,12));
        details.AddThemeColorOverride("default_color",new Color("e1eae9"));details.AddThemeFontSizeOverride("normal_font_size",20);
        body.AddChild(details);
        return dialog;
    }

    internal static void Show(Node parent,ConfirmationDialog dialog)
    {
        // Use the caller's viewport, not the dialog's own Window. Leave room for the title bar.
        var size=parent.GetViewport().GetVisibleRect().Size;
        // AcceptDialog can shrink to its children after popup; keep a usable scroll area.
        var request=new Vector2I(Math.Clamp((int)size.X-32,1,900),Math.Clamp((int)size.Y-80,1,500));
        dialog.MinSize=request;
        dialog.PopupCentered(request);
    }
}
