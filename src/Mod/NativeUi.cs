using Godot;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using Crew=LanCrew.Plugin;

namespace Sts2LanCoop.Mod;

internal sealed class UiAction
{
    public Button Node { get; }
    public string Text { get=>Node.Text; set=>Node.TooltipText=Node.Text=value; }
    public bool Disabled { get=>Node.Disabled; set=>Node.Disabled=value; }
    public UiAction(Node parent,string text,Action action,string? name=null,string? glyph=null,string? tone=null,int size=23,Action? onModalBlocked=null)
    {
        var footer=parent is HBoxContainer;
        Node=new Button{Name=name??"Action",Text=text,TooltipText=text,ClipText=true,
            TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis,
            SizeFlagsHorizontal=footer?Control.SizeFlags.ExpandFill:Control.SizeFlags.Fill,
            CustomMinimumSize=new Vector2(0,footer?62:54)};
        tone??=text.Contains("删除")||text.StartsWith("清空")?"danger":
            text.StartsWith("确认")||text.StartsWith("保存")||text is "连接房间" or "创建房间" or "继续此对局" or "复制完整邀请"?"go":"plain";
        Crew.Paint(Node,glyph,tone,size);
        void Run(){
            if(Node.Disabled||!Node.IsVisibleInTree()||Node.IsQueuedForDeletion())return;
            if(NativeUi.Allows(Node))action();else onModalBlocked?.Invoke();
        }
        // A submenu can leave and re-enter the tree. Balance the managed delegate
        // once per tree entry instead of permanently disabling a reusable button.
        var signal=new TreeSignal(()=>Node.Pressed+=Run,()=>Node.Pressed-=Run);
        Node.TreeEntered+=signal.Attach;Node.TreeExiting+=signal.Detach;
        parent.AddChild(Node);
    }
}

internal static class NativeUi
{
    public static LineEdit Input(Node parent,string value,int max=160)
    {
        var input=new LineEdit{Text=value,MaxLength=max,CustomMinimumSize=new Vector2(0,54),ExpandToTextLength=false};
        input.Theme=InputTheme;parent.AddChild(input);return input;
    }
    private static Theme? inputTheme;
    internal static Theme InputTheme {
        get {
            if(inputTheme!=null)return inputTheme;
            var theme=new Theme();
            theme.SetStylebox("normal","LineEdit",Crew.Plate("0d1b27","586f7d",14,8));
            var ring=Crew.Plate("0d1b27","ffe2a1",14,8);ring.DrawCenter=false;ring.SetBorderWidthAll(2);
            theme.SetStylebox("focus","LineEdit",ring);
            theme.SetStylebox("read_only","LineEdit",Crew.Plate("202d37","3c4a54",14,8));
            theme.SetColor("font_uneditable_color","LineEdit",new Color("a3b0b8"));
            theme.SetColor("caret_color","LineEdit",new Color("ffe2a1"));
            theme.SetColor("font_color","LineEdit",new Color("fff1d6"));
            theme.SetColor("font_placeholder_color","LineEdit",new Color("bdcbc7"));
            theme.SetFontSize("font_size","LineEdit",24);
            return inputTheme=theme;
        }
    }
    private sealed class FocusOrder { internal Control[] Controls=[]; internal NodePath[] Paths=[]; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Node,FocusOrder> FocusOrders=new();
    private static readonly List<NativePage> Pages=[];
    internal static NativePage? Top=>Pages.LastOrDefault(p=>GodotObject.IsInstanceValid(p)&&!p.IsQueuedForDeletion()&&p.IsVisibleInTree());
    internal static bool Allows(Control control)=>Top is not {} page||page.IsAncestorOf(control);
    public static void Track(NativePage page)
    {
        Pages.Add(page);page.TreeExiting+=()=>Pages.Remove(page);Crew.TrackPage(page);
    }
    public static bool HandleInput(InputEvent e)
    {
        if(Top is not {} top || !(e.IsActionPressed("ui_cancel") || e is InputEventKey{Pressed:true,Echo:false,Keycode:Key.Escape}))return false;
        top.GetViewport().SetInputAsHandled();
        if(!top.Busy || top.CanCancelBusy)top.CloseRequested?.Invoke();
        return true;
    }
    public static Label Label(Node parent,string text,int size=24,bool heading=false)
    {
        var label=new Label{AutowrapMode=TextServer.AutowrapMode.WordSmart,Text=text,
            MouseFilter=Control.MouseFilterEnum.Ignore,SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};
        // Inherit the game theme instead of loading shared fonts during submenu construction.
        label.BeginBulkThemeOverride();
        try {
            label.AddThemeFontSizeOverride("font_size",size);
            label.AddThemeColorOverride("font_color",new Color(heading?"f3d397":size<=21?"bdcbd3":"e1eae9"));
        }
        finally { label.EndBulkThemeOverride(); }
        parent.AddChild(label);return label;
    }
    public static void FocusLoop(Node root)=>UpdateFocus(root,null);
    internal static void FocusPage(Node root,Control preferred)=>UpdateFocus(root,preferred);
    private static void UpdateFocus(Node root,Control? preferred)
    {
        // Opening a lease/recovery notice must not let the underlying lobby steal focus.
        if(Top is {} modal && root!=modal && !modal.IsAncestorOf(root))return;
        var controls=Walk(root).OfType<Control>().Where(c=>c.FocusMode!=Control.FocusModeEnum.None && c.IsVisibleInTree() && !c.IsQueuedForDeletion() &&
            c is not BaseButton{Disabled:true} && c is not LineEdit{Editable:false} && (c is not NButton b||b.IsEnabled)).ToArray();
        var paths=controls.Select(c=>c.GetPath()).ToArray();
        var previous=FocusOrders.GetOrCreateValue(root);
        if(!controls.SequenceEqual(previous.Controls)||!paths.SequenceEqual(previous.Paths)){
            for(int i=0;i<controls.Length;i++)
            {
                var c=controls[i];
                c.FocusPrevious=c.FocusNeighborTop=paths[(i+controls.Length-1)%controls.Length];
                c.FocusNext=c.FocusNeighborBottom=paths[(i+1)%controls.Length];
                if(root is NativePage && c is Button and not OptionButton){c.FocusNeighborLeft=c.FocusPrevious;c.FocusNeighborRight=c.FocusNext;}
            }
            previous.Controls=controls;previous.Paths=paths;
        }
        if(preferred!=null && controls.Contains(preferred)){preferred.GrabFocus();return;}
        if(root is NativePage page && Top==page && controls.Length>0 && !controls.Contains(page.GetViewport().GuiGetFocusOwner()))controls[0].GrabFocus();
    }
    public static IEnumerable<Node> Walk(Node root)
    {foreach(var child in root.GetChildren()){yield return child;foreach(var node in Walk(child))yield return node;}}
    public static void Dismiss(string name){foreach(var page in Pages.Where(p=>p.Name==name).ToArray())page.QueueFree();}
    public static void Notice(Node parent,string title,string text)
    {
        if(Crew.EndingNotice(parent,title,ref text))_=Confirm(parent,title,text,null);
    }
    public static Task<bool> Confirm(Node parent,string title,string text,string? confirm="确认",string pageName="LanNotice")
    {
        var done=new TaskCompletionSource<bool>();
        bool brief=title.Length<=18 && text.Length<=46 && !text.Contains('\n') && (confirm?.Length??0)<=12;
        var page=new NativePage{Name=pageName,Heading=title,Dialog=true,Brief=brief};
        parent.GetTree().Root.AddChild(page);
        var content=Label(page.Body,text,24);
        if(brief)content.HorizontalAlignment=HorizontalAlignment.Center;
        void Finish(bool answer){if(page.IsQueuedForDeletion())return;page.QueueFree();done.TrySetResult(answer);}
        var cancel=new UiAction(page.Footer,confirm==null?"知道了":"取消",()=>Finish(false));
        if(confirm!=null)new UiAction(page.Footer,confirm,()=>Finish(true));
        page.CloseRequested=()=>Finish(false);
        // Root-mounted prompts belong to their caller, including a NativePage
        // (save browser) or NMainMenu (solo continue), not only multiplayer menus.
        void OwnerExited()=>Finish(false);
        parent.TreeExiting+=OwnerExited;
        page.TreeExiting+=()=>{
            if(GodotObject.IsInstanceValid(parent))parent.TreeExiting-=OwnerExited;
            done.TrySetResult(false);
        };
        FocusLoop(page);cancel.Node.GrabFocus();return done.Task;
    }
}

// Plain controls only: no separate Window/Popup or root focus subscriptions.
// Both wait modes share a fixed line width; changing names and seconds never resize the frame.
internal sealed class WaitPlaque
{
    private const int Width=648;
    internal readonly Control Frame=new(){Name="WaitPlaque",MouseFilter=Control.MouseFilterEnum.Ignore};
    private readonly Panel rim,face;
    internal readonly ScrollContainer Scroll=new(){Position=new(42,88),FollowFocus=true,HorizontalScrollMode=ScrollContainer.ScrollMode.Disabled};
    internal readonly VBoxContainer Body=new(){SizeFlagsHorizontal=Control.SizeFlags.ExpandFill,Alignment=BoxContainer.AlignmentMode.Center,SizeFlagsVertical=Control.SizeFlags.ExpandFill};
    internal readonly HBoxContainer Footer=new(){Size=new(276,62),Alignment=BoxContainer.AlignmentMode.Center};
    private readonly Control owner;
    internal WaitPlaque(Control owner,string heading){
        this.owner=owner;owner.AddChild(Frame);
        rim=Crew.Stone(Frame,0,"15232b","aa8956",32);face=Crew.Stone(Frame,7,"203743","405663",27);
        var title=NativeUi.Label(Frame,heading,32,true);title.HorizontalAlignment=HorizontalAlignment.Center;
        title.Position=new(42,19);title.Size=new(Width-84,50);
        Crew.Divider(Frame,Width/2,76,138);
        Frame.AddChild(Scroll);Scroll.AddChild(Body);Body.AddThemeConstantOverride("separation",6);
        Frame.AddChild(Footer);owner.Resized+=Fit;SetAction(true);
    }
    internal void SetAction(bool show){
        int h=show?308:224;
        if(Frame.Size.Y==h)return;
        Frame.Size=rim.Size=new(Width,h);face.Size=new(Width-14,h-14);
        Scroll.Size=new(Width-84,h-(show?196:116));
        Footer.Position=new((Width-276)/2,h-92);Footer.Visible=show;Fit();
    }
    private void Fit(){
        var (x,y,s)=CrewLayout.Fit(owner.Size.X,owner.Size.Y,Frame.Size.X,Frame.Size.Y,0,0,Crew.PanelScalePercent);
        Frame.Scale=Vector2.One*s;Frame.Position=new(x,y);
    }
}

internal partial class NativePage : Control
{
    public NativePage(){Ready+=Build;}
    public string Heading {get;init;}="";
    public bool Dialog {get;init;}
    public bool Form {get;init;}
    internal bool Waiting {get;init;}
    internal bool Brief {get;init;}
    internal WaitPlaque? Plaque {get;private set;}
    public VBoxContainer Body {get;private set;}=null!;
    public HBoxContainer Footer {get;private set;}=null!;
    public Label Status {get;private set;}=null!;
    public ScrollContainer Scroll {get;private set;}=null!;
    public Action? CloseRequested {get;set;}
    private Control _layout=null!;
    public bool Busy {get;set;}
    public bool CanCancelBusy {get;init;}
    private void Build()
    {
        Prepare();
        var previous=GetViewport().GuiGetFocusOwner();
        NativeUi.Track(this);
        TreeExiting+=()=>{
            if(GodotObject.IsInstanceValid(previous)&&!previous.IsQueuedForDeletion()&&previous.IsVisibleInTree()&&NativeUi.Allows(previous))previous.GrabFocus();
        };
        if(Plaque==null){SizeBody();Fit();}
    }
    private void SizeBody()=>Scroll.Size=new Vector2(_layout.Size.X-96,_layout.Size.Y-(Status.Visible?286:198));
    // Build the complete subtree before attaching it, avoiding layout/theme work
    // for every intermediate row. Existing callers may still rely on Ready.
    internal void Prepare()
    {
        if(_layout!=null)return;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);MouseFilter=MouseFilterEnum.Stop;ZIndex=80;
        var mask=new ColorRect{Color=new Color(Waiting?"070f17ae":"060f17de")};AddChild(mask);mask.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        if(Waiting){
            Plaque=new WaitPlaque(this,Heading);_layout=Plaque.Frame;
            Body=Plaque.Body;Scroll=Plaque.Scroll;Footer=Plaque.Footer;
            Status=NativeUi.Label(Body,"",21);Status.Visible=false;return;
        }
        // Fixed-width role cards and save columns keep the wide layout. Short forms
        // and prompts use less horizontal space so narrow screens need less scaling.
        int width=Brief?720:Dialog?984:Form?1080:1240, height=Brief?336:Dialog?560:Form?856:944;
        int inner=width-96;
        _layout=new Control{Size=new Vector2(width,height)};AddChild(_layout);
        Crew.Stone(_layout,0,"14242e",Crew.Brass,32).Size=_layout.Size;
        Crew.Stone(_layout,7,"172c39","405663",27).Size=new(width-14,height-14);
        var title=NativeUi.Label(_layout,Heading,Dialog?32:36,true);title.Position=new Vector2(48,18);title.Size=new Vector2(inner,60);
        if(Dialog)title.HorizontalAlignment=HorizontalAlignment.Center;
        Crew.Divider(_layout,width/2,78,Dialog?152:width/2-48);
        title.ClipText=true;title.MaxLinesVisible=1;title.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
        Scroll=new ScrollContainer{Position=new Vector2(48,92),Size=new Vector2(inner,height-198),FollowFocus=true,
            HorizontalScrollMode=ScrollContainer.ScrollMode.Disabled};_layout.AddChild(Scroll);
        Body=new VBoxContainer{SizeFlagsHorizontal=SizeFlags.ExpandFill};Body.AddThemeConstantOverride("separation",12);Scroll.AddChild(Body);
        if(Brief){Body.SizeFlagsVertical=SizeFlags.ExpandFill;Body.Alignment=BoxContainer.AlignmentMode.Center;}
        Status=NativeUi.Label(_layout,"",21);Status.Position=new Vector2(48,height-179);Status.Size=new Vector2(inner,66);
        Status.ClipText=true;Status.MaxLinesVisible=2;Status.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;Status.Visible=false;
        Status.AddThemeColorOverride("font_color",new Color("9de4ce"));Status.MouseFilter=MouseFilterEnum.Pass;
        Status.VisibilityChanged+=SizeBody;
        Footer=new HBoxContainer{Position=new Vector2(48,height-86),Size=new Vector2(inner,62),Alignment=BoxContainer.AlignmentMode.Center};
        _layout.AddChild(Footer);Footer.AddThemeConstantOverride("separation",18);
        Resized+=Fit;
    }
    private void Fit()
    {
        var (x,y,scale)=CrewLayout.Fit(Size.X,Size.Y,_layout.Size.X,_layout.Size.Y,0,0,Crew.PanelScalePercent);
        _layout.Scale=Vector2.One*scale;_layout.Position=new Vector2(x,y);
    }
    public override void _Input(InputEvent e){if(NativeUi.Top==this)NativeUi.HandleInput(e);}
}
