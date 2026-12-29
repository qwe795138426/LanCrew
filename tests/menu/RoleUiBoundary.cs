// Only the scene resource, engine signals and model art are synthetic. The selection controller,
// ordinary join page, controls, refresh, confirm and cancellation are the production sources.
using Godot;
using MegaCrit.Sts2.addons.mega_text;
namespace Godot
{
    public class ReferenceRect:Control{public bool EditorOnly;public Color BorderColor;public float BorderWidth;}
    public static class Callable{public static Action<T> From<T>(Action<T> action)=>action;}
}
namespace MegaCrit.Sts2.addons.mega_text
{
    public class MegaLabel:Label{public void SetTextAutoSize(string value)=>Text=value;}
    public class MegaRichTextLabel:Label{public bool BbcodeEnabled;}
}
namespace MegaCrit.Sts2.Core.Nodes.GodotExtensions
{public class NClickableControl{public static class SignalName{public const string Released="Released";}}}
namespace MegaCrit.Sts2.Core.Nodes.Screens.MainMenu
{
    public class NSubmenuButton:MegaCrit.Sts2.Core.Nodes.GodotExtensions.NButton
    {
        public NSubmenuButton(){
            var panel=new TextureRect{Name="BgPanel"};AddChild(panel);
            var icon=new TextureRect{Name="%SubmenuPortrait"};AddChild(icon);
            icon.AddChild(new TextureRect{Name="Frame"});icon.AddChild(new TextureRect{Name="Lock"});
            AddChild(new MegaLabel{Name="%Title"});AddChild(new MegaRichTextLabel{Name="%Description"});
        }
        public void SetEnabled(bool value)=>Disabled=!value;public void Disable()=>Disabled=true;
        public void SetMeta(string name,string value){}
        public void Connect(string signal,Action<Control> handler)=>Pressed+=()=>handler(this);
    }
}
namespace MegaCrit.Sts2.Core.Models
{
    public record ModelId(string Entry);public record CharacterModel(ModelId Id,Texture2D? CharacterSelectIcon);
    public static class ModelDb{public static CharacterModel[] AllCharacters=>[];}
}
