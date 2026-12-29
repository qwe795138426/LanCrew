using Godot;
using HarmonyLib;
using System.Text.Json;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
namespace LanCrew;
public static partial class Plugin {
    sealed record Options(int Backups=5,int Corner=1,int Opacity=90,bool ConfirmEvery=false,bool AllowPeerReload=false,float? HudX=null,float? HudY=null,
        int HudScale=100,int PanelScale=100,bool AutoCollapse=false,string? QuickChat=null);
    static Options options=new();
    static int AutoLimit=>options.Backups;
    internal static int HudScalePercent=>options.HudScale;
    internal static int PanelScalePercent=>options.PanelScale;
    internal static bool AutoCollapseEnabled=>options.AutoCollapse;
    internal static string[] QuickChatWords()=>ChatPhrases.Resolve(options.QuickChat);
    static string Config=>ProjectSettings.GlobalizePath("user://sts2_lan_coop/crew.json");
    static Options ParseOptions(string raw){
        var o=JsonSerializer.Deserialize<Options>(raw);
        if(o is not {Backups:>=1 and <=10,Corner:>=0 and <=3,Opacity:>=40 and <=100})return new();
        if(o is not {HudScale:>=70 and <=130,PanelScale:>=80 and <=120})o=o with {HudScale=100,PanelScale=100};
        if(!string.IsNullOrWhiteSpace(o.QuickChat)){
            if(ChatPhrases.TryParse(o.QuickChat,out var phrases,out _))o=o with {QuickChat=ChatPhrases.Serialize(phrases)};
            else o=o with {QuickChat=null};
        }else if(o.QuickChat!=null)o=o with {QuickChat=null};
        return o is {HudX:>=0 and <=1,HudY:>=0 and <=1}?o:o with {HudX=null,HudY=null};
    }
    static long reloadPolicyGeneration;
    static void ApplyOptions(Options next){
        // A revoke followed by a re-enable cannot authorize an already pending request.
        if(next.ConfirmEvery!=options.ConfirmEvery || next.AllowPeerReload!=options.AllowPeerReload)reloadPolicyGeneration++;
        options=next;
    }
    static void LoadOptions(){if(File.Exists(Config))ApplyOptions(ParseOptions(File.ReadAllText(Config)));}
    internal static void Configure(object panel){
        var key=(LineEdit)AccessTools.Field(panel.GetType(),"_reloadKey").GetValue(panel)!;
        var declared=(VBoxContainer?)AccessTools.Field(panel.GetType(),"_optionsHost")?.GetValue(panel);
        var host=declared??(key.GetParent() as VBoxContainer ?? throw new InvalidOperationException("缺少设置分组容器。"));
        var list=declared!=null?host:new VBoxContainer();
        if(declared==null){host.AddChild(list);host.MoveChild(list,key.GetIndex()+1);}
        list.AddThemeConstantOverride("separation",8);
        void Heading(string title){
            var l=new Label{Text=title,MouseFilter=Control.MouseFilterEnum.Ignore,SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};
            Ink(l,26,Gold);list.AddChild(l);
        }
        void Row(string icon,string title,string hint,Control control){
            if(control is CheckButton toggle)Paint(toggle,size:20);
            var line=EntryRow(list,icon,title,hint);control.CustomMinimumSize=new Vector2(208,48);
            control.SizeFlagsVertical=Control.SizeFlags.ShrinkCenter;line.AddChild(control);
        }
        SpinBox Number(int lo,int hi,int step,int value,string suffix){
            var spin=new SpinBox{MinValue=lo,MaxValue=hi,Step=step,Value=value,Suffix=suffix};
            var edit=spin.GetLineEdit();Ink(edit,22,Cream);edit.Alignment=HorizontalAlignment.Center;
            edit.Theme=NativeUi.InputTheme;return spin;
        }
        LineEdit TextValue(string value,int max,string hint){
            var input=new LineEdit{Text=value,MaxLength=max,PlaceholderText=hint,Alignment=HorizontalAlignment.Center};
            Ink(input,22,Cream);input.Theme=NativeUi.InputTheme;return input;
        }
        Heading("队伍面板、缩放与备份");
        var count=Number(1,10,1,AutoLimit,"份");Row("archive","自动备份","手动备份与收藏单独保留",count);
        var corner=new OptionButton();foreach(var s in new[]{"左上","右上","左下","右下"})corner.AddItem(s);corner.Select(options.Corner);Paint(corner,null,"plain",21);
        Row("settings-2","队伍面板","更换角落可清除拖动位置",corner);
        var opacity=Number(40,100,5,options.Opacity,"%");Row("signal","面板不透明度","40% 至 100%",opacity);
        var hudScale=TextValue(options.HudScale.ToString(),3,"70–130");Row("users","同行面板独立缩放","70% 至 130%，仍受屏幕边界限制",hudScale);
        var panelScale=TextValue(options.PanelScale.ToString(),3,"80–120");Row("settings-2","页面面板独立缩放","80% 至 120%，不影响同行面板与游戏界面",panelScale);
        var collapse=new CheckButton{ButtonPressed=options.AutoCollapse};Row("history","空闲自动收起同行面板","可选，默认关；展开后 20 秒无操作自动收起",collapse);
        Heading("快速 SL 行为");
        var confirm=new CheckButton{ButtonPressed=options.ConfirmEvery};
        Row("history","每次确认快速 SL","开启后房主每次确认，含队友直发；失步必确认",confirm);
        var peer=new CheckButton{ButtonPressed=options.AllowPeerReload};
        Row("history","允许队友直接 SL（默认关）","仅限可信队伍！队友可不经批准撤销全员进度",peer);
        LineEdit? quick=null;
        if(panel is LanPanel owner){
            owner._hudScale=hudScale;owner._panelScale=panelScale;owner._autoCollapse=collapse;quick=owner._quickChatInput;
        }
        editors.Add(panel,()=>Build());
        Options Build(){
            int ParseScale(LineEdit input,string label,int lo,int hi){
                if(!int.TryParse(input.Text.Trim(),out var value)||value<lo||value>hi)
                    throw new InvalidDataException($"{label}应为 {lo}–{hi} 的整数。");
                return value;
            }
            var hud=ParseScale(hudScale,"同行面板缩放",70,130);
            var page=ParseScale(panelScale,"页面面板缩放",80,120);
            string? quickChat=null;
            if(quick!=null){
                if(!ChatPhrases.TryParse(quick.Text,out var phrases,out var error))throw new InvalidDataException(error);
                quickChat=string.IsNullOrWhiteSpace(quick.Text)?null:ChatPhrases.Serialize(phrases);
            }
            return new((int)count.Value,corner.Selected,(int)opacity.Value,confirm.ButtonPressed,peer.ButtonPressed,
                corner.Selected==options.Corner?options.HudX:null,corner.Selected==options.Corner?options.HudY:null,
                hud,page,collapse.ButtonPressed,quickChat);
        }
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object,Func<Options>> editors=new();
    internal static void ValidateOptions(object panel){
        if(editors.TryGetValue(panel,out var read))_=read();
    }
    internal static void SaveOptions(object __instance){
        if(!editors.TryGetValue(__instance,out var read))return;
        StoreOptions(read());
    }
    static void StoreOptions(Options next){WriteOptions(Config,next);ApplyOptions(next);}
    static void WriteOptions(string path,Options next){
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(next));File.Move(path+".tmp",path,true);
    }
}
