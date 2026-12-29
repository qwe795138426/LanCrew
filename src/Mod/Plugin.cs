using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform.Null;

namespace Sts2LanCoop.Mod;

internal static class LanRuntime
{
    internal static void Attach()
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        tree.Root.CallDeferred(Node.MethodName.AddChild, new LanMobileLifecycle { Name = "LanMobileLifecycle" });
        LobbyWarmup.Start(tree);
        tree.ProcessFrame += QuickReload.Tick;
        tree.ProcessFrame += HostDiagnostics.Tick;
    }
}

[HarmonyPatch(typeof(NMultiplayerSubmenu), nameof(NMultiplayerSubmenu._Ready))]
internal static class MultiplayerMenuPatch
{
    private static void Postfix(NMultiplayerSubmenu __instance)
    {
        MultiplayerUi.Attach(__instance);
    }
}

// Change only the null-platform local identity while our own LAN session is active.
// Steam identity and the native game-message registry are untouched.
[HarmonyPatch(typeof(NullPlatformUtilStrategy), nameof(NullPlatformUtilStrategy.GetLocalPlayerId))]
internal static class LocalIdentityPatch
{
    private static bool Prefix(ref ulong __result)
    {
        if (!LanSession.Active || RunStorage.Solo) return true;
        __result = LanSession.LocalId;
        return false;
    }
}

[HarmonyPatch(typeof(NullPlatformUtilStrategy), nameof(NullPlatformUtilStrategy.GetPlayerName))]
internal static class LocalNamePatch
{
    private static bool Prefix(ulong playerId, ref string __result)
    {
        if (!LanSession.Active || RunStorage.Solo) return true;
        var name = playerId == LanSession.LocalId ? LanSession.Settings.PlayerName : AdmissionTransport.Name(playerId);
        if (name == null) return true;
        __result = name;
        return false;
    }
}
