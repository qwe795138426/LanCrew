using System.Security.Cryptography;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2LanCoop.Core;

// All saved lobbies pin the same native snapshot. No previous connection or deadline is involved.
internal sealed class SavedLobby(string session, RunEntry entry, SerializableRun run, string environment,string scope)
{
    internal string Checkpoint { get; } = Digest(run);
    internal string Environment { get; } = AdmissionWire.Hash(environment) ? environment : throw new InvalidDataException("模组检查未完成。");
    internal bool CheckFailed { get; set; }
    private bool started;

    internal static ulong[] Roster(IEnumerable<ulong> ids)
    {
        var roster=ids.Order().ToArray();
        if (roster.Length is <2 or >4 || roster[0]!=1 || roster.Distinct().Count()!=roster.Length)
            throw new InvalidDataException("续局队伍无效。");
        return roster;
    }
    internal static string Digest(SerializableRun save)
    {
        var writer=new PacketWriter{WarnOnGrow=false};
        save.Serialize(writer);
        return Convert.ToHexString(SHA256.HashData(writer.Buffer.AsSpan(0,writer.BytePosition)));
    }
    internal static void CheckReceived(AdmissionMessage grant, SerializableRun received, JoinProfile profile,string localEnvironment)
    {
        SavedRoleChoice.Validate(grant);
        profile.Require(grant,localEnvironment);
        if (!grant.Slots.Any(s=>s.NativeId==grant.Slot && s.NativeId>1) ||
            !Roster(received.Players.Select(p=>p.NetId)).SequenceEqual(grant.Slots.Select(s=>s.NativeId).Order()) || Digest(received)!=grant.Checkpoint)
            throw new InvalidDataException("收到的保存点、模组环境或角色已变化，请重新查看房间。");
    }
    internal bool Start(string room, RunEntry current, string currentEnvironment, SerializableRun native, bool trusted,string currentScope)
    {
        if (started || !trusted || currentScope!=scope || room!=session || !RunCatalog.SameRevision(entry,current) || Environment!=currentEnvironment ||
            !Roster(native.Players.Select(p=>p.NetId)).SequenceEqual(current.Slots.Select(s=>s.NativeId).Order()) || Digest(native)!=Checkpoint) return false;
        return started=true;
    }
}
