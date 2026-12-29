using Godot;
namespace LanCrew;
public static partial class Plugin {
    internal static (string text,string color) NetworkBadge(double rtt,double jitter,double loss){
        if(rtt<=0)return ("待采样",Muted);
        var (state,ink)=loss>=.05?("丢包","ffac99"):rtt>=250?("高延迟","ffac99"):jitter>=40?("抖动","ffac99"):
            loss>=.015||rtt>=120||jitter>=15?("波动",Gold):("流畅",Mint);
        return ($"{rtt:0}ms · {state}",ink);
    }
    internal static string PreviewLine(string line){
        var text=Clean(line);
        if(text.Length<=36)return text;
        return text[..(char.IsHighSurrogate(text[34])?34:35)]+"…";
    }
    static Label Bubble(Node parent){
        var bubble=new Label{MouseFilter=Control.MouseFilterEnum.Ignore,Visible=false,MaxLinesVisible=3,
            AutowrapMode=TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize=new Vector2(308,0)};
        Ink(bubble,17,Cream);bubble.AddThemeStyleboxOverride("normal",Plate("10202df5",Brass,11,7));
        parent.AddChild(bubble);return bubble;
    }
    // Separate sibling: incoming chat must never shift the hit target under the pointer.
    static void FitBubble(Label bubble,Control box){
        if(!bubble.Visible)return;
        var screen=box.GetViewportRect().Size;
        var rect=box.GetGlobalRect();var size=bubble.Size;
        var low=screen.Y-Math.Min(110,screen.Y*.35f);
        var high=Math.Min(128,screen.Y*.5f);
        float scale=Math.Min(1,Math.Min(screen.X/Math.Max(size.X,1),
            Math.Max(0,Math.Max(low-rect.End.Y,rect.Position.Y-high)-6)/Math.Max(size.Y,1)));
        var x=Math.Clamp(rect.Position.X,0,Math.Max(0,screen.X-size.X*scale));
        if(x<Math.Min(screen.X*.34f,360))high=Math.Max(high,screen.Y*.38f);
        float below=low-rect.End.Y-6,above=rect.Position.Y-high-6;
        scale=Math.Min(scale,Math.Max(0,Math.Max(above,below))/Math.Max(size.Y,1));
        bubble.Scale=Vector2.One*scale;
        bubble.Position=new(x,below>=size.Y*scale?rect.End.Y+6:rect.Position.Y-size.Y*scale-6);
    }
    // Opt-in for informational messages only. Never infer safety from user-provided text.
    static Label? activeToast;
    static void ClearToast(){
        var old=activeToast;activeToast=null;
        if(GodotObject.IsInstanceValid(old)){old!.Hide();old.QueueFree();}
    }
    internal static void HudToast(string text){
        if(!GodotObject.IsInstanceValid(hud))return;
        if(hud!.Visible){Toast(hud,text);return;}
        // The native pause menu hides the HUD but has its own SL button. Keep only
        // its action feedback visible, not chat previews or notices over a decision.
        if(Sts2LanCoop.Mod.NativeUi.Top==null && pages.OfType<MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu.NPauseMenu>()
            .FirstOrDefault(p=>GodotObject.IsInstanceValid(p)&&p.IsVisibleInTree()) is {} pause)Toast(pause,text);
    }
    internal static void Toast(Node parent,string text){
        if(!GodotObject.IsInstanceValid(parent)||!parent.IsInsideTree()||parent.IsQueuedForDeletion())return;
        if(parent is Control c&&!c.IsVisibleInTree())return;
        ClearToast();
        var bubble=activeToast=Bubble(parent);bubble.ZIndex=10;bubble.Text=PreviewLine(text);
        bubble.CustomMinimumSize=new Vector2(430,0);bubble.Show();bubble.ResetSize();
        var timer=new Godot.Timer{OneShot=true,WaitTime=5,ProcessMode=Node.ProcessModeEnum.Always,IgnoreTimeScale=true};
        bubble.AddChild(timer);
        var viewport=bubble.GetViewport();
        void Fit(){
            var extent=parent is Control control?control.Size:viewport.GetVisibleRect().Size;
            var scale=Math.Clamp((extent.X-20)/Math.Max(1,bubble.Size.X),0,1);
            bubble.Scale=Vector2.One*scale;bubble.Position=new((extent.X-bubble.Size.X*scale)/2,extent.Y*.09f);
        }
        void Dismiss(){if(!bubble.IsQueuedForDeletion()){bubble.QueueFree();bubble.Hide();}}
        void Changed(){if(!bubble.IsVisibleInTree())Dismiss();}
        void Detach(){
            if(activeToast==bubble)activeToast=null;
            bubble.TreeExiting-=Detach;bubble.Resized-=Fit;bubble.VisibilityChanged-=Changed;
            if(GodotObject.IsInstanceValid(viewport))viewport.SizeChanged-=Fit;
            if(GodotObject.IsInstanceValid(timer)){timer.Stop();timer.Timeout-=Dismiss;}
        }
        bubble.TreeExiting+=Detach;bubble.VisibilityChanged+=Changed;bubble.Resized+=Fit;viewport.SizeChanged+=Fit;
        timer.Timeout+=Dismiss;timer.Start();Fit();
    }
}
