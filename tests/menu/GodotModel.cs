// Managed scene/signal boundary only. This is not Godot rendering, layout, font
// shaping, native signal ABI or frame-time evidence. Production UI files link unchanged.
using System.Collections;
namespace Godot;

static class Metrics
{
    internal static int Nodes, Styles, Themes, ThemeChanges, LiveThemeChanges, FocusWrites, FocusGrabs, Connects, Disconnects, SyncLoads, ThreadedLoads,ThreadedGets;
    internal static bool Quiet=false, ForbidSyncResources=false, StrictLifetime=false;
    internal static int FreedWrites;
    internal static void Reset(){Nodes=Styles=Themes=ThemeChanges=LiveThemeChanges=FocusWrites=FocusGrabs=Connects=Disconnects=SyncLoads=ThreadedLoads=ThreadedGets=0;}
}
public class GodotObject
{
    internal bool freed;
    protected void Writing(){if(Metrics.StrictLifetime && freed){Metrics.FreedWrites++;throw new ObjectDisposedException(GetType().Name);}}
    public static bool IsInstanceValid(GodotObject? value)=>value!=null&&!value.freed;
}
public class Node : GodotObject
{
    public enum ProcessModeEnum{Always}
    static int serial;
    internal static readonly List<Node> queued=[];
    readonly List<Node> children=[];
    Node? parent;
    bool inside,ready,queuedForDeletion;
    public string Name {get;set;}
    public event Action? TreeEntered,TreeExiting,Ready;
    public event Action<Node>? ChildExitingTree;
    public Node(){Name=GetType().Name+(++serial);Metrics.Nodes++;}
    public void AddChild(Node node)
    {
        Writing();
        if(node.parent!=null)throw new Exception("double parent");
        children.Add(node);node.parent=this;
        if(inside)node.Enter();
    }
    internal void Enter(){inside=true;TreeEntered?.Invoke();foreach(var child in children.ToArray())child.Enter();if(!ready){ready=true;Ready?.Invoke();}}
    internal void Exit(){
        // Descendants exit first. ChildExitingTree still observes a live child.
        foreach(var child in children.ToArray().Reverse())child.Exit();TreeExiting?.Invoke();parent?.ChildExitingTree?.Invoke(this);
        inside=false;if(World.Tree.Viewport.Focus==this)World.Tree.Viewport.Focus=null;
    }
    public void RemoveChild(Node node){if(node.inside)node.Exit();children.Remove(node);node.parent=null;}
    public void MoveChild(Node node,int index){children.Remove(node);children.Insert(index,node);}
    public int GetIndex()=>parent?.children.IndexOf(this)??0;
    public Node GetParent()=>parent!;
    public T GetParent<T>() where T:Node=>(T)parent!;
    public Node[] GetChildren()=>children.ToArray();
    public bool HasNode(string path)=>GetNodeOrNull<Node>(path)!=null;
    public T GetNode<T>(string path) where T:Node=>GetNodeOrNull<T>(path)??throw new Exception("Missing node "+path);
    public T? GetNodeOrNull<T>(string path) where T:Node
    {
        Node? node=this;foreach(var part in path.Split('/'))node=node?.children.FirstOrDefault(c=>c.Name==part);return node as T;
    }
    public bool IsInsideTree()=>inside;
    public bool IsAncestorOf(Node n){for(var p=n.parent;p!=null;p=p.parent)if(p==this)return true;return false;}
    public bool IsQueuedForDeletion()=>queuedForDeletion;
    public void QueueFree(){if(queuedForDeletion)return;queuedForDeletion=true;queued.Add(this);}
    internal static void Flush(){while(queued.Count>0){var list=queued.ToArray();queued.Clear();foreach(var node in list)node.Free();}}
    public void Free(){if(freed)return;if(parent!=null)parent.RemoveChild(this);else if(inside)Exit();foreach(var c in children.ToArray())c.Free();children.Clear();freed=true;TreeEntered=null;TreeExiting=null;Ready=null;ChildExitingTree=null;ClearSignals();}
    protected virtual void ClearSignals(){}
    public SceneTree GetTree()=>inside?World.Tree:throw new Exception("tree access while detached");
    public Viewport GetViewport()=>World.Tree.Viewport;
    public NodePath GetPath()=>new((parent?.GetPath().Value??"")+"/"+Name);
    public Task ToSignal(SceneTree tree,string signal)=>tree.NextFrame();
    public void CallDeferred(string method,params object[] args){}
    internal int NodeSignals=>(TreeEntered?.GetInvocationList().Length??0)+(TreeExiting?.GetInvocationList().Length??0)+(Ready?.GetInvocationList().Length??0)+(ChildExitingTree?.GetInvocationList().Length??0);
}
public record NodePath(string Value);
public record struct Vector2(float X,float Y)
{
    public static Vector2 Zero=>new(0,0);
    public static Vector2 One=>new(1,1);
    public static Vector2 operator*(Vector2 a,float b)=>new(a.X*b,a.Y*b);
}
public struct Color(string value)
{
    public string Value=value;
    public Color Darkened(float x)=>this;
    public Color Lightened(float x)=>this;
}
public enum HorizontalAlignment {Center}
public class Control : Node
{
    public enum SizeFlags {Fill,ExpandFill,ShrinkCenter}
    public enum FocusModeEnum {None,All}
    public enum MouseFilterEnum {Ignore,Stop,Pass}
    public enum LayoutPreset {FullRect,CenterBottom,TopWide,TopLeft,TopRight}
    bool visible=true;int bulk;
    Theme? theme;
    Vector2 size;
    public event Action? VisibilityChanged,Resized;
    public bool Visible {get=>visible;set{Writing();if(value==visible)return;visible=value;NotifyVisibility();}}
    void NotifyVisibility(){VisibilityChanged?.Invoke();foreach(var c in GetChildren().OfType<Control>())c.NotifyVisibility();}
    public Vector2 Size {get=>size;set{Writing();if(size==value)return;size=value;Resized?.Invoke();}}
    public float RotationDegrees{get;set;}
    public Vector2 Position {get;set;}
    public Vector2 Scale {get;set;}=Vector2.One;
    public Vector2 CustomMinimumSize {get;set;}
    public SizeFlags SizeFlagsHorizontal {get;set;}
    public SizeFlags SizeFlagsVertical {get;set;}
    public MouseFilterEnum MouseFilter {get;set;}
    public FocusModeEnum FocusMode {get;set;}
    public string TooltipText {get;set;}="";
    public int ZIndex {get;set;}
    public float OffsetLeft {get;set;} public float OffsetRight {get;set;} public float OffsetTop {get;set;} public float OffsetBottom {get;set;}
    internal int ThemeAssignments;
    public Theme? Theme {get=>theme;set{ThemeAssignments++;theme=value;Changed();}}
    public Dictionary<string,object> Overrides {get;}=[];
    void Changed(){if(bulk>0)return;Metrics.ThemeChanges++;if(IsInsideTree())Metrics.LiveThemeChanges++;}
    public void BeginBulkThemeOverride()=>bulk++;
    public void EndBulkThemeOverride(){bulk--;Changed();}
    public void AddThemeFontSizeOverride(string key,int value){Overrides[key]=value;Changed();}
    public void AddThemeConstantOverride(string key,int value){Overrides[key]=value;Changed();}
    public void AddThemeColorOverride(string key,Color value){Overrides[key]=value;Changed();}
    public void AddThemeStyleboxOverride(string key,StyleBoxFlat value){Overrides[key]=value;Changed();}
    NodePath prev=new(""),next=new(""),top=new(""),bottom=new(""),left=new(""),right=new("");
    public NodePath FocusPrevious {get=>prev;set{prev=value;Metrics.FocusWrites++;}}
    public NodePath FocusNext {get=>next;set{next=value;Metrics.FocusWrites++;}}
    public NodePath FocusNeighborTop {get=>top;set{top=value;Metrics.FocusWrites++;}}
    public NodePath FocusNeighborBottom {get=>bottom;set{bottom=value;Metrics.FocusWrites++;}}
    public NodePath FocusNeighborLeft {get=>left;set{left=value;Metrics.FocusWrites++;}}
    public NodePath FocusNeighborRight {get=>right;set{right=value;Metrics.FocusWrites++;}}
    public bool IsVisibleInTree()=>IsInsideTree()&&Visible&&(GetParent() is not Control p||p.IsVisibleInTree());
    public void GrabFocus(){Writing();if(!IsVisibleInTree())throw new Exception("detached/hidden focus");Metrics.FocusGrabs++;GetViewport().Focus=this;}
    public void SetAnchorsAndOffsetsPreset(LayoutPreset preset){if(preset==LayoutPreset.FullRect)Size=new(1920,1080);}
    public virtual void _Input(InputEvent e){}
    protected override void ClearSignals(){VisibilityChanged=null;Resized=null;}
    internal int ControlSignals=>NodeSignals+(VisibilityChanged?.GetInvocationList().Length??0)+(Resized?.GetInvocationList().Length??0);
}
public class Container:Control{}
public class BoxContainer:Container {public enum AlignmentMode{Center}public AlignmentMode Alignment{get;set;}}
public class VBoxContainer:BoxContainer{}
public class HBoxContainer:BoxContainer{}
public class Panel:Control{}
public class PanelContainer:Container{}
public class Timer:Node{public bool OneShot,IgnoreTimeScale;public double WaitTime;public ProcessModeEnum ProcessMode;public event Action? Timeout;public void Start(){}public void Fire()=>Timeout?.Invoke();}
public class CanvasLayer:Node{public int Layer{get;set;}}
public class ColorRect:Control{public Color Color{get;set;}}
public class ScrollContainer:Container
{
    public enum ScrollMode{Disabled}public ScrollMode HorizontalScrollMode{get;set;}public bool FollowFocus{get;set;}
    public static class MethodName{public const string EnsureControlVisible="EnsureControlVisible";}
}
public static class TextServer
{
    public enum OverrunBehavior{NoTrimming,TrimEllipsis}public enum AutowrapMode{Off,WordSmart}
}
public class Label:Control
{
    public HorizontalAlignment HorizontalAlignment{get;set;}
    string text="";
    public string Text{get=>text;set{Writing();text=value;}}public bool ClipText{get;set;}public int MaxLinesVisible{get;set;}
    public TextServer.OverrunBehavior TextOverrunBehavior{get;set;}public TextServer.AutowrapMode AutowrapMode{get;set;}
}
public class BaseButton:Control
{
    Action? pressed;
    public BaseButton(){FocusMode=FocusModeEnum.All;}
    public bool Disabled{get;set;}public bool ButtonPressed{get;set;}public bool ToggleMode{get;set;}
    public event Action Pressed {add{pressed+=value;Metrics.Connects++;}remove{pressed-=value;Metrics.Disconnects++;}}
    internal void EmitPressed()=>pressed?.Invoke();
    // A user's activation, unlike emitting Pressed directly, toggles first.
    internal void Click(){if(Disabled||!IsVisibleInTree())return;if(ToggleMode)ButtonPressed=!ButtonPressed;EmitPressed();}
    public void SetPressedNoSignal(bool value)=>ButtonPressed=value;
    public int PressedHandlers=>pressed?.GetInvocationList().Length??0;
    protected override void ClearSignals(){pressed=null;base.ClearSignals();}
}
public class Button:BaseButton
{
    public string Text{get;set;}="";public bool ClipText{get;set;}public TextServer.OverrunBehavior TextOverrunBehavior{get;set;}
    public Texture2D? Icon{get;set;}
}
public class CheckButton:Button{}
public class OptionButton:Button{public int Selected{get;set;}public bool FitToLongestItem{get;set;}=true;internal List<string> Items{get;}=[];public void AddItem(string item,int id=-1)=>Items.Add(item);public void Select(int item)=>Selected=item;public void Clear()=>Items.Clear();public event Action<int>? ItemSelected;internal void SelectAndNotify(int item){Select(item);ItemSelected?.Invoke(item);}public int GetSelectedId()=>Selected;}
public class LineEdit:Control
{
    string text="";
    public LineEdit(){FocusMode=FocusModeEnum.All;}
    public string Text{get=>text;set{Writing();if(text==value)return;text=value;TextChanged?.Invoke(value);}}
    public event Action<string>? TextChanged,TextSubmitted;
    public bool Secret{get;set;}public bool Editable{get;set;}=true;public bool ExpandToTextLength{get;set;}
    public int MaxLength{get;set;}public string PlaceholderText{get;set;}="";public HorizontalAlignment Alignment{get;set;}
    public void Submit()=>TextSubmitted?.Invoke(Text);
    protected override void ClearSignals(){TextChanged=null;TextSubmitted=null;base.ClearSignals();}
}
public class SpinBox:Control
{
    readonly LineEdit edit=new();public SpinBox(){AddChild(edit);}
    public double MinValue{get;set;}public double MaxValue{get;set;}public double Step{get;set;}public double Value{get;set;}
    public string Suffix{get;set;}="";public LineEdit GetLineEdit()=>edit;
}
public class TextureRect:Control
{
    public enum StretchModeEnum{KeepCentered,KeepAspectCentered}public StretchModeEnum StretchMode{get;set;}public Color Modulate{get;set;}public Texture2D? Texture{get;set;}
}
public class TabBar:Control
{
    public enum AlignmentMode{Center}public AlignmentMode TabAlignment{get;set;}
}
public class Resource:GodotObject{}
public class Texture2D:Resource{}
public class PackedScene:Resource{public T Instantiate<T>() where T:Node,new()=>new();}
public class StyleBoxFlat:Resource
{
    public StyleBoxFlat(){Metrics.Styles++;}
    public Color BgColor{get;set;}public Color BorderColor{get;set;}public Color ShadowColor{get;set;}
    public int CornerDetail{get;set;}public int ShadowSize{get;set;}public bool DrawCenter{get;set;}=true;
    public int BorderWidthLeft{get;set;}public int BorderWidthBottom{get;set;}
    public int ContentMarginLeft{get;set;}public int ContentMarginRight{get;set;}public int ContentMarginTop{get;set;}public int ContentMarginBottom{get;set;}
    public void SetBorderWidthAll(int value)=>BorderWidthLeft=BorderWidthBottom=value;public void SetCornerRadiusAll(int value){}
}
public class Theme:Resource
{
    public Theme(){Metrics.Themes++;}public Dictionary<string,object> Values{get;}=[];
    public void SetFontSize(string key,string type,int value)=>Values[type+key]=value;
    public void SetConstant(string key,string type,int value)=>Values[type+key]=value;
    public void SetColor(string key,string type,Color value)=>Values[type+key]=value;
    public void SetStylebox(string key,string type,StyleBoxFlat value)=>Values[type+key]=value;
}
public class Image:IDisposable{public Error LoadSvgFromString(string svg,float scale)=>Error.Ok;public void Dispose(){}}
public static class ImageTexture{public static Texture2D CreateFromImage(Image image)=>new();}
public enum Error{Ok,Busy,Failed}
public static class GD
{
    public static void Print(object line){if(!Metrics.Quiet)Console.WriteLine(line);}
    public static void PushError(object line)=>throw new Exception(line.ToString());
    internal static Action<string>? WarningSink=null;
    public static void PushWarning(object line){WarningSink?.Invoke(line.ToString()??"");if(!Metrics.Quiet)Console.WriteLine("WARNING "+line);}
    public static T Load<T>(string path) where T:Resource,new(){Metrics.SyncLoads++;if(Metrics.ForbidSyncResources)throw new Exception("synchronous resource load");return new();}
}
public static class ResourceLoader
{
    public enum ThreadLoadStatus{InvalidResource,InProgress,Failed,Loaded}
    static readonly Dictionary<string,int> polls=[];
    internal static Error RequestResult=Error.Ok;
    internal static ThreadLoadStatus? StatusOverride=null;
    public static Error LoadThreadedRequest(string path){Metrics.ThreadedLoads++;if(RequestResult==Error.Ok)polls[path]=0;return RequestResult;}
    public static ThreadLoadStatus LoadThreadedGetStatus(string path)=>StatusOverride??(!polls.ContainsKey(path)?ThreadLoadStatus.InvalidResource:++polls[path]<3?ThreadLoadStatus.InProgress:ThreadLoadStatus.Loaded);
    public static Resource LoadThreadedGet(string path){
        if(!polls.TryGetValue(path,out var p)||p<3)throw new Exception("blocking or repeated threaded get");
        polls.Remove(path);Metrics.ThreadedGets++;
        return path.EndsWith("tscn")?new PackedScene():new Texture2D();
    }
}
public enum Key{Escape}
public class InputEvent{public bool Cancel{get;set;}public bool IsActionPressed(string key)=>Cancel;}
public class InputEventKey:InputEvent{public bool Pressed{get;set;}public bool Echo{get;set;}public Key Keycode{get;set;}}
public static class DisplayServer{public static string Clipboard="";public static string ClipboardGet()=>Clipboard;public static void ClipboardSet(string value)=>Clipboard=value;}
public static class Collections
{
    public readonly struct Variant{public string AsString()=>"";public string[] AsStringArray()=>[];}
    public class Dictionary{public Variant this[string key]=>default;}
    public class Array<T>:System.Collections.Generic.List<T>{}
}
public static class IP{public static Collections.Array<Collections.Dictionary> GetLocalInterfaces()=>[];}
public static class ProjectSettings{public static string GlobalizePath(string path)=>Path.GetFullPath(path.Replace("user://","./"));}
public static class Engine{public static ulong Frame;public static ulong GetProcessFrames()=>Frame;}
public class Viewport:Node
{
#if REAL_SYNC
    internal Vector2 VisibleSize=new(1920,1080);
    public (Vector2 Position,Vector2 Size) GetVisibleRect()=>(default,VisibleSize);
#endif
    internal Control? Focus;public Control GuiGetFocusOwner()=>Focus!;public void SetInputAsHandled(){}
}
public class SceneTree
{
    public static class SignalName{public const string ProcessFrame="frame";}
    public Node Root{get;}=new(){Name="root"};public Viewport Viewport{get;}=new();
    public event Action? ProcessFrame;
    readonly List<TaskCompletionSource> next=[];
    public SceneTree()=>Root.Enter();
    public Task ToSignal(SceneTree tree,string signal)=>tree.NextFrame();
#if REAL_SYNC
    public SceneTreeTimer CreateTimer(double seconds)=>new();
    public Task ToSignal(SceneTreeTimer timer,string signal)=>NextFrame();
    public void Quit()=>throw new Exception("Game quit forbidden in fixture");
#endif
    public Task NextFrame(){var done=new TaskCompletionSource();next.Add(done);return done.Task;}
    public void Tick(){Engine.Frame++;ProcessFrame?.Invoke();var list=next.ToArray();next.Clear();foreach(var done in list)done.SetResult();Node.Flush();}
    internal int FrameHandlers=>ProcessFrame?.GetInvocationList().Length??0;
    internal int FrameWaiters=>next.Count;
}
public static class World{public static readonly SceneTree Tree=new();}
