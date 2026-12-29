namespace Sts2LanCoop.Mod;

// Main-thread subscription lifetime. Re-entering the same submenu must neither
// multiply handlers nor leave its buttons permanently disconnected.
internal sealed class TreeSignal(Action connect, Action disconnect)
{
    private bool attached;
    internal void Attach()
    {
        if(attached)return;
        connect();attached=true;
    }
    internal void Detach()
    {
        if(!attached)return;
        attached=false;disconnect();
    }
}
