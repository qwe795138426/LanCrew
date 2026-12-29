using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

internal static class RunStateTrust
{
    public static bool Trusted { get; private set; } = true;
    internal static long DivergenceGeneration { get; private set; }
    public static UntrustedRunKeys Keys => new(ProjectSettings.GlobalizePath($"user://sts2_lan_coop/untrusted/{RunStorage.Scope}"));
    // A committed reload that cannot be finalized is untrusted, but it is
    // not itself evidence of a network checksum mismatch.
    internal static bool ProtectiveStop { get; private set; }
    internal static string Warning => ProtectiveStop ? "SL 已中止，请停止操作并重新组队" : "已失步，请停止操作并重新组队";
    public static void Reset() { Trusted=true; ProtectiveStop=false; }
    public static void Recovered() => Reset();
    // Cleanup may have removed RunState, and journaling may fail. Neither may make a
    // committed reload failure trusted or prevent the coordinator's recovery path.
    internal static void FailReload(bool divergence)
    {
        var generation=QuickReload.RoomGeneration;
        try { Mark(protective:!divergence); }
        catch(Exception ex) { Console.Error.WriteLine("[LanCrew] SL 失步记录未完成，保留恢复点："+ex.GetType().Name); }
        finally { if(generation==QuickReload.RoomGeneration)Trusted=false; }
    }
    public static void Protect(SerializableRun run) => Keys.Mark(RunStorage.Key(run));
    public static void Mark(bool protective=false)
    {
        if (!LanSession.Active || !RunManager.Instance.IsInProgress) return;
        DivergenceGeneration++;
        if(!Trusted){if(!protective)ProtectiveStop=false;return;}
        ProtectiveStop=protective;
        Trusted = false;
        try
        {
            if (SaveLibrary.ActiveEntry is { } entry)
                Protect(SaveLibrary.Decode(SaveLibrary.Catalog.ReadPayload(entry)));
        }
        catch (IOException ex) { GD.PushError("[STS2 LAN Co-op] 失步标记未能落盘，当前会话仍停止归档覆盖；请保留有效存档。" + ex.GetType().Name); }
        catch (UnauthorizedAccessException ex) { GD.PushError("[STS2 LAN Co-op] 无权写入失步标记，当前会话仍停止归档覆盖；请保留有效存档。" + ex.GetType().Name); }
        var generation=QuickReload.RoomGeneration;
        LanCrew.Plugin.Diverged();
        if(generation!=QuickReload.RoomGeneration)return;
        LanStateTrace.Record(ProtectiveStop?"reload-protected":"checkpoint-protected", new { HasCheckpoint = SaveLibrary.ActiveEntry != null });
        LanStateTrace.Flush();
        GD.PushWarning(ProtectiveStop ? "[LanCrew] SL 未完成，保护最近有效归档，停止覆盖续玩检查点。" :
            "[STS2 LAN Co-op] 已检测到局内失步，保留最近有效归档，停止覆盖续玩检查点。");
    }
}

[HarmonyPatch(typeof(ChecksumTracker), "CompareChecksums")]
internal static class ProtectDivergedHost
{
    private static void Prefix(object localChecksum, NetChecksumData remoteChecksum)
    {
        if (!LanSession.Active) return;
        var local = (NetChecksumData)AccessTools.Field(localChecksum.GetType(), "data").GetValue(localChecksum)!;
        if (local.id == remoteChecksum.id && local.checksum != remoteChecksum.checksum) RunStateTrust.Mark();
    }
}
[HarmonyPatch(typeof(ChecksumTracker), "OnReceivedStateDivergenceMessage")]
internal static class ProtectDivergedPeer
{
    private static void Prefix() => RunStateTrust.Mark();
}
