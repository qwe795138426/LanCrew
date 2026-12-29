namespace Sts2LanCoop.Mod;

internal static partial class RunStorage
{
    // Opening a browser is inspection, not authority to restore a working slot or
    // retry destructive retirement. Explicit load/delete/conflict actions own those writes.
    public static void Recover()
    {
        SaveLibrary.Catalog.InspectRetired();
    }
}
