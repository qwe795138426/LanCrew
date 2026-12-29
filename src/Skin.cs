using Godot;
namespace LanCrew;
public static partial class Plugin {
    internal const string Slate="10202dfa", Brass="ad905e", Tile="1a303f", Seam="425a69";
    const string Gold="f3d397", Cream="fff1d6", Mint="9de4ce", Muted="bdcbc7";
    static readonly Dictionary<string,Texture2D> art=new();
    static readonly Dictionary<string,List<Action<Texture2D>>> waitingIcons=new();
    static readonly HashSet<string> attemptedIcons=[];
    internal static Texture2D? Icon(string name)=>art.GetValueOrDefault(name);
    static void BindIcon<T>(T control,string name,Action<T,Texture2D> assign) where T:Control {
        if(Icon(name) is {} icon){assign(control,icon);return;}
        if(attemptedIcons.Contains(name))return;
        if(!waitingIcons.TryGetValue(name,out var pending))waitingIcons[name]=pending=[];
        var weak=new WeakReference<T>(control);
        pending.Add(texture=>{
            if(weak.TryGetTarget(out var target)&&GodotObject.IsInstanceValid(target)&&!target.IsQueuedForDeletion())assign(target,texture);
        });
    }
    internal static void WarmIcon(string name){
        attemptedIcons.Add(name);
        var icon=DecodeIcon(name);
        if(!waitingIcons.Remove(name,out var pending)||icon==null)return;
        foreach(var assign in pending)assign(icon);
    }
    static Texture2D? DecodeIcon(string name){
        if(art.TryGetValue(name,out var icon))return icon;
        try{
            using var stream=typeof(Plugin).Assembly.GetManifestResourceStream("LanCrew.icons."+name+".svg");
            if(stream==null)return null;
            using var reader=new StreamReader(stream);
            using var image=new Image();
            if(image.LoadSvgFromString(reader.ReadToEnd().Replace("currentColor","#ffffff"),1f)!=Error.Ok)return null;
            return art[name]=ImageTexture.CreateFromImage(image);
        }catch(Exception ex){Console.Error.WriteLine(ex.Message);return null;}
    }
    internal static StyleBoxFlat Plate(string fill,string edge,int x=12,int y=8){
        var s=new StyleBoxFlat{BgColor=new Color(fill),BorderColor=new Color(edge),ContentMarginLeft=x,ContentMarginRight=x,ContentMarginTop=y,ContentMarginBottom=y};
        s.SetBorderWidthAll(1);s.SetCornerRadiusAll(8);return s;
    }
    // Decorative controls never participate in focus or hit testing.
    internal static Panel Stone(Control parent,int inset,string fill,string edge,int cut){
        var panel=new Panel{MouseFilter=Control.MouseFilterEnum.Ignore,Position=new(inset,inset)};
        var style=Plate(fill,edge,0,0);style.CornerDetail=1;style.SetCornerRadiusAll(cut);
        if(inset==0){style.SetBorderWidthAll(2);style.ShadowSize=12;style.ShadowColor=new Color("00000080");}
        panel.AddThemeStyleboxOverride("panel",style);parent.AddChild(panel);return panel;
    }
    internal static void Divider(Control parent,int center,int y,int radius){
        void Accent(int x,int top,int w,int h,float angle=0)=>parent.AddChild(new ColorRect{
            Color=new Color("c39e62"),MouseFilter=Control.MouseFilterEnum.Ignore,
            Position=new(x,top),Size=new(w,h),RotationDegrees=angle});
        Accent(center-radius,y,radius-17,1);Accent(center+17,y,radius-17,1);Accent(center,y-6,9,9,45);
    }
    static void Ink(Control c,int size,string color){
        c.BeginBulkThemeOverride();
        try { c.AddThemeFontSizeOverride("font_size",size);c.AddThemeColorOverride("font_color",new Color(color)); }
        finally { c.EndBulkThemeOverride(); }
    }
    // Main-thread, immutable after publication. No font/resource load on a menu click;
    // unspecified fonts still inherit the game's theme. Only UI resources are shared.
    static readonly Dictionary<(string Tone,int Size,string Type),Theme> buttonThemes=new();
    internal static void Paint(Button b,string? glyph=null,string tone="plain",int size=18){
        string type=b is CheckButton?"CheckButton":b is OptionButton?"OptionButton":"Button";
        if(!buttonThemes.TryGetValue((tone,size,type),out var theme))buttonThemes[(tone,size,type)]=theme=ButtonTheme(tone,size,type);
        if(b.Theme!=theme)b.Theme=theme;
        if(glyph!=null)BindIcon(b,glyph,static (button,texture)=>button.Icon=texture);
    }
    static Theme ButtonTheme(string tone,int size,string type){
        var theme=new Theme();
        var (fill,hover,down,line,ink)=tone switch {
            "go"=>("20544d","29675c","163d39","68a998",Cream),
            "danger"=>("552d36","713944","3e2028","c47b72","ffdbcd"),
            "gold"=>("40372a","58492f","30281e",Brass,Gold),
            "hud"=>("10202df5","223c4b","172f40",Brass,Gold),
            "tab"=>("192d3a","274252","3b3428",Seam,Cream),
            _=>("223746","314d60","142735","546d7b","e9e5d9")};
        // Keep the content rectangle identical across states. Focus is an overlay,
        // not a replacement fill: danger/selection must survive keyboard focus.
        void State(string state,string background,string border,string text,string? icon=null){
            var style=Plate(background,border,size<18?7:12,size<18?6:9);
            if(type=="Button" && size>=20){style.SetCornerRadiusAll(11);style.CornerDetail=1;}
            if(state=="focus"){style.DrawCenter=false;style.SetBorderWidthAll(2);}
            if(tone=="tab" && state is "pressed" or "hover_pressed")style.BorderWidthBottom=3;
            theme.SetStylebox(state,type,style);
            theme.SetColor(state=="normal"?"font_color":"font_"+state+"_color",type,new Color(text));
            theme.SetColor("icon_"+state+"_color",type,new Color(icon??text));
        }
        theme.SetFontSize("font_size",type,size);theme.SetConstant("h_separation",type,8);
        State("normal",fill,line,ink,tone=="go"?Mint:ink);
        State("hover",hover,tone=="danger"?"f39c8b":"d6b77f",Cream);
        State("pressed",down,line,Gold);
        State("hover_pressed",down,tone=="danger"?"f39c8b":Gold,Gold);
        State("disabled","202d37","3c4a54","a3b0b8");
        State("focus",fill,"ffe2a1",ink);
        return theme;
    }
    static Button Tool(Node parent,string title,string? icon,Action click,string tone="plain",int size=18){
        var b=new Button{Text=title,SizeFlagsVertical=Control.SizeFlags.ShrinkCenter};
        void Press(){if(b.IsVisibleInTree()&&!b.IsQueuedForDeletion())Guard(click);}
        Paint(b,icon,tone,size);b.Pressed+=Press;b.TreeExiting+=()=>b.Pressed-=Press;
        parent.AddChild(b);return b;
    }
    static Label Caption(Node parent,string text,int size,string ink){
        var l=new Label{Text=text,MouseFilter=Control.MouseFilterEnum.Ignore,SizeFlagsHorizontal=Control.SizeFlags.ExpandFill,ClipText=true,TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis};
        Ink(l,size,ink);parent.AddChild(l);return l;
    }
    static StyleBoxFlat? entryStyle;
    static HBoxContainer EntryRow(Node parent,string icon,string title,string detail){
        var panel=new PanelContainer();parent.AddChild(panel);
        if(entryStyle==null){entryStyle=Plate(Tile,Seam,18,12);entryStyle.BorderWidthLeft=2;}
        panel.AddThemeStyleboxOverride("panel",entryStyle);
        var row=new HBoxContainer();panel.AddChild(row);row.AddThemeConstantOverride("separation",14);
        var glyph=new TextureRect{Modulate=new Color(Gold),StretchMode=TextureRect.StretchModeEnum.KeepCentered,CustomMinimumSize=new Vector2(34,0)};
        row.AddChild(glyph);BindIcon(glyph,icon,static (rect,texture)=>rect.Texture=texture);
        var block=new VBoxContainer{SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};row.AddChild(block);
        Caption(block,title,23,Cream).TooltipText=title;
        // Ellipsis + autowrap collapses an auto-sized Label to 1px in a VBox.
        Sts2LanCoop.Mod.NativeUi.Label(block,detail,19);
        return row;
    }
    static void StyleTabs(TabBar tabs){
        tabs.SizeFlagsHorizontal=Control.SizeFlags.Fill;
        tabs.TabAlignment=TabBar.AlignmentMode.Center;
        tabs.AddThemeFontSizeOverride("font_size",21);
        var focus=Plate(Tile,Gold);focus.DrawCenter=false;focus.SetBorderWidthAll(2);
        tabs.AddThemeStyleboxOverride("tab_focus",focus);
        foreach(var state in new[]{"selected","unselected","hovered"}){
            bool active=state=="selected";
            var style=Plate(active?"3b3428":state=="hovered"?"314d60":Tile,active?Brass:Seam,16,10);
            style.BorderWidthBottom=active?3:1;
            tabs.AddThemeStyleboxOverride("tab_"+state,style);
            tabs.AddThemeColorOverride("font_"+state+"_color",new Color(active?Gold:state=="hovered"?Cream:Muted));
        }
    }
}