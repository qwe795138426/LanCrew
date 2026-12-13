using Godot;
using HarmonyLib;
using System.Text.Json;
namespace LanCrew;
public static partial class Plugin {
    sealed record Options(int Backups=5,int Corner=0,int Opacity=90,bool ConfirmEvery=false);
    static Options options=new();
    static int AutoLimit=>options.Backups;
    static string Config=>ProjectSettings.GlobalizePath("user://sts2_lan_coop/crew.json");
    static Options ParseOptions(string raw){
        var o=JsonSerializer.Deserialize<Options>(raw);
        return o is {Backups:>=1 and <=10,Corner:>=0 and <=3,Opacity:>=40 and <=100}?o:new();
    }
    static void LoadOptions(){if(File.Exists(Config))options=ParseOptions(File.ReadAllText(Config));}
    static void Configure(object panel){
        var key=(LineEdit)AccessTools.Field(panel.GetType(),"_reloadKey").GetValue(panel)!;
        var group=key.GetParent();
        var row=new HBoxContainer();group.AddChild(row);group.MoveChild(row,key.GetIndex()+1);
        void Text(string label)=>Call("NativeUi","Label",row,label,21,false);
        Text("自动备份");var count=new SpinBox{MinValue=1,MaxValue=10,Step=1,Value=AutoLimit};row.AddChild(count);
        Text("队伍位置");var corner=new OptionButton();foreach(var s in new[]{"左上","右上","左下","右下"})corner.AddItem(s);corner.Select(options.Corner);row.AddChild(corner);
        Text("不透明度");var opacity=new SpinBox{MinValue=40,MaxValue=100,Step=5,Value=options.Opacity,Suffix="%"};row.AddChild(opacity);

        var confirm=new CheckButton{Text="房主每次快速 SL 都确认",ButtonPressed=options.ConfirmEvery};
        confirm.AddThemeColorOverride("font_color",new Color("382410"));group.AddChild(confirm);group.MoveChild(confirm,row.GetIndex()+1);
        editors.Add(panel,()=>new((int)count.Value,corner.Selected,(int)opacity.Value,confirm.ButtonPressed));
        Call("NativeUi","FocusLoop",AccessTools.Field(panel.GetType(),"_layer").GetValue(panel));
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object,Func<Options>> editors=new();
    static void SaveOptions(object __instance){
        if(!editors.TryGetValue(__instance,out var read))return;
        var next=read();var path=Config;
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(next));File.Move(path+".tmp",path,true);options=next;
    }
    static void Layout(VBoxContainer box){
        box.Modulate=new Color(1,1,1,options.Opacity/100f);
        void Fit(){var size=box.GetViewportRect().Size;
            box.Position=new Vector2(options.Corner%2==0?16:Math.Max(16,size.X-box.Size.X-16),options.Corner<2?128:Math.Max(16,size.Y-box.Size.Y-110));}
        box.Resized+=Fit;var viewport=box.GetViewport();viewport.SizeChanged+=Fit;box.TreeExiting+=()=>viewport.SizeChanged-=Fit;Fit();
    }
}