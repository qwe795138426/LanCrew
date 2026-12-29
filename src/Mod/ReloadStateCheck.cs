using System.Security.Cryptography;
using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Inspect the rebuilt world, NOT attempt.Save/Bytes or the last on-disk checkpoint.
internal static class ReloadStateCheck
{
    internal static string Capture(IEnumerable<ulong> expected)
    {
        var manager=RunManager.Instance;
        var state=manager.DebugOnlyGetState() ?? throw new IOException("本机尚无已载入的对局状态。");
        if(!expected.Order().SequenceEqual(state.Players.Select(p=>p.NetId).Order()) || manager.IsCleaningUp || manager.IsChangingRooms)
            throw new IOException("本机角色或场景仍在变化，未通过跨端核对。");
        var live=manager.ToSave(null);
        var writer=new PacketWriter { WarnOnGrow=false };
        NetFullCombatState.FromRun(state,null).Serialize(writer);
        return Digest(JsonSerializer.SerializeToUtf8Bytes(live,JsonSerializationUtility.GetTypeInfo<SerializableRun>()),
            writer.Buffer.AsSpan(0,writer.BytePosition),$"{state.CurrentRoom?.GetType().FullName}|{state.CurrentRoomCount}|{state.NextRoomId}");
    }
    internal static string Digest(byte[] live,ReadOnlySpan<byte> combat,string location)
    {
        using var doc=JsonDocument.Parse(live);
        // Same canonical byte sequence; no MemoryStream growth or joined snapshot copy.
        var json=new System.Buffers.ArrayBufferWriter<byte>(live.Length+4096);
        using(var writer=new Utf8JsonWriter(json))Write(writer,doc.RootElement,true);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(json.WrittenSpan);
        hash.AppendData(combat);
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(location));
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private static void Write(Utf8JsonWriter writer,JsonElement value,bool root=false,string field="")
    {
        if(value.ValueKind==JsonValueKind.Object){
            writer.WriteStartObject();
            foreach(var p in value.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal)){
                // Clocks, UI drawings and historic per-client timing are not gameplay state.
                var name=p.Name; // JsonProperty.Name decodes a new string on each access.
                if(root && name is "save_time" or "run_time" or "win_time" or "num_reloads" or "platform_type" or "map_drawings" or "map_point_history")continue;
                writer.WritePropertyName(name);Write(writer,p.Value,field:name);
            }
            writer.WriteEndObject();
        }else if(value.ValueKind==JsonValueKind.Array){
            IEnumerable<JsonElement> items=value.EnumerateArray();
            if(field=="players")items=items.OrderBy(p=>p.GetProperty("net_id").ToString(),StringComparer.Ordinal);
            if(field=="events_seen")items=items.OrderBy(p=>p.GetRawText(),StringComparer.Ordinal);
            writer.WriteStartArray();foreach(var item in items)Write(writer,item);writer.WriteEndArray();
        }else value.WriteTo(writer);
    }
}
