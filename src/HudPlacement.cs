using Godot;
namespace LanCrew;
public static partial class Plugin {
    // Distances are in viewport units, not scaled button coordinates.
    internal sealed class HudDrag {
        Vector2 press, origin;
        public bool Held {get;private set;}
        public bool Moving {get;private set;}
        public void Start(Vector2 point,Vector2 position){press=point;origin=position;Held=true;Moving=false;}
        public Vector2? Move(Vector2 point){
            if(!Held)return null;
            Moving|=point.DistanceSquaredTo(press)>=64;
            return Moving?origin+point-press:null;
        }
        public void Cancel(){Held=Moving=false;}
    }
    internal static (float x,float y,float scale) PlaceHud(float width,float height,float w,float h,int corner,float? u,float? v)=>PlaceHud(width,height,w,h,corner,u,v,1f);
    internal static (float x,float y,float scale) PlaceHud(float width,float height,float w,float h,int corner,float? u,float? v,float userScale){
        float top=Math.Min(128,height*.50f),bottom=Math.Min(110,height*.35f);
        float margin=Math.Min(16,width*.1f);
        float cap=Math.Clamp(userScale,0.5f,1.3f);
        float Scale()=>Math.Min(cap,Math.Min((width-2*margin)/Math.Max(1,w),(height-top-bottom)/Math.Max(1,h)));
        float scale=Scale();
        float Left()=>Math.Clamp(u*width??(corner%2==0?margin:width),margin,Math.Max(margin,width-margin-w*scale));
        // The portrait column may extend below the invite row, including on expansion.
        if(Left()<Math.Min(width*.34f,360)){
            top=Math.Max(top,height*.38f);scale=Scale();
        }
        return (Left(),Math.Clamp(v*height??(corner<2?0:height),top,Math.Max(top,height-bottom-h*scale)),scale);
    }
    static (float x,float y,float scale) HudRect(float width,float height,float w,float h,int corner)=>
        PlaceHud(width,height,w,h,corner,null,null);
    static Action Layout(VBoxContainer box,Button tab){
        var viewport=box.GetViewport();var drag=new HudDrag();
        Vector2? preview=null;
        void Fit(){
            if(!GodotObject.IsInstanceValid(box)||!box.IsInsideTree()||box.IsQueuedForDeletion())return;
            var size=box.GetViewportRect().Size;
            if(size.X<=0||size.Y<=0)return;
            var (x,y,scale)=PlaceHud(size.X,size.Y,box.Size.X,box.Size.Y,options.Corner,
                preview?.X/size.X??options.HudX,preview?.Y/size.Y??options.HudY,options.HudScale/100f);
            box.Modulate=new Color(1,1,1,options.Opacity/100f);
            box.Scale=Vector2.One*scale;box.Position=new Vector2(x,y);
        }
        void Cancel(){drag.Cancel();preview=null;Fit();}
        void Pointer(InputEvent e){
            if(!tab.IsVisibleInTree()||e is not InputEventMouse pointer)return;
            var point=tab.GetGlobalTransformWithCanvas()*pointer.Position;
            if(e is InputEventMouseButton{ButtonIndex:MouseButton.Left} mouse){
                if(mouse.Pressed){drag.Start(point,box.Position);return;}
                if(!drag.Held)return;
                preview=drag.Move(point);
                if(!drag.Moving){
                    drag.Cancel();
                    if(new Rect2(Vector2.Zero,tab.Size).HasPoint(mouse.Position))tab.ButtonPressed=!tab.ButtonPressed;
                    return;
                }
                Fit();var size=box.GetViewportRect().Size;
                if(size.X>0&&size.Y>0){
                    var p=box.Position/size;
                    Guard(()=>StoreOptions(options with {HudX=p.X,HudY=p.Y}));
                }
                Cancel();
            }else if(e is InputEventMouseMotion motion&&drag.Held){
                if(!motion.ButtonMask.HasFlag(MouseButtonMask.Left)){Cancel();return;}
                preview=drag.Move(point);if(preview!=null)Fit();
            }
        }
        void Detach(){
            box.TreeExiting-=Detach;box.Resized-=Fit;
            if(GodotObject.IsInstanceValid(tab)){tab.GuiInput-=Pointer;tab.VisibilityChanged-=Cancel;}
            if(GodotObject.IsInstanceValid(viewport))viewport.SizeChanged-=Cancel;
        }
        // Keep keyboard activation; mouse toggle is decided only on release, never during drag.
        tab.ButtonMask=0;tab.GuiInput+=Pointer;tab.VisibilityChanged+=Cancel;
        box.Resized+=Fit;viewport.SizeChanged+=Cancel;box.TreeExiting+=Detach;Fit();return Cancel;
    }
}
