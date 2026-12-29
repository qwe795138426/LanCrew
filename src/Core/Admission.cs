using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sts2LanCoop.Core;

public sealed record PeerCapabilities
{
    public string Platform { get; init; } = "";
    public int ReloadVersion { get; init; }
    public int RunStateVersion { get; init; }
    public bool CanReload => ReloadVersion == 3 && Platform is "Windows" or "Linux" or "Android";
}

public sealed partial record AdmissionMessage
{
    [JsonRequired] public int Protocol { get; init; } = 6;
    [JsonRequired] public string CrewVersion { get; init; } = LanCrew.Plugin.Version;
    public PeerCapabilities Capabilities { get; init; } = new();
    public string Operation { get; init; } = "info";
    public string Error { get; init; } = "";
    public string Session { get; init; } = "";
    public string Token { get; init; } = "";
    public string Revision { get; init; } = "";
    public string Adventure { get; init; } = "";
    public string EnvironmentHash { get; init; } = "";
    public string Checkpoint { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Resume { get; init; }
    public bool Running { get; init; }
    public bool RequiresRunState { get; init; }
    public int Count { get; init; }
    public int Act { get; init; }
    public int Floor { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public ulong Person { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public ulong Slot { get; init; }
    public List<SlotSummary> Slots { get; init; } = [];
    public Dictionary<string, string> Names { get; init; } = [];
    public List<string> Occupied { get; init; } = [];
    public List<string> NativeMessages { get; init; } = [];
}

// Captured by the ordinary platform file check, never accepted from an admission grant.
// Mobile launchers can represent a verified host manifest differently on disk, so pin both sides.
internal sealed record JoinProfile(string Session,string HostEnvironment,string LocalEnvironment)
{
    internal void Require(AdmissionMessage room,string local)
    {
        if (room.Session!=Session || !AdmissionWire.Hash(HostEnvironment) || !AdmissionWire.Hash(LocalEnvironment) ||
            local!=LocalEnvironment || room.Resume && HostEnvironment!=room.EnvironmentHash)
            throw new InvalidDataException("房间或模组环境已变化，请重新检查后加入。");
    }
}

public static class AdmissionWire
{
    internal static bool Hash(string? value) => value is {Length:64} && value.All(char.IsAsciiHexDigit);
    public static readonly byte[] Magic = [0xF3, 0x53, 0x4C, 0x32];
    public static bool IsControl(byte[] data) => data.AsSpan().StartsWith(Magic);
    public static byte[] Encode(AdmissionMessage message)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message);
        if (json.Length > 512 * 1024) throw new InvalidDataException("角色资料超过传输上限。");
        return [.. Magic, .. json];
    }
    internal static bool IsNamesEnvelope(byte[] packet) => packet.Length>=5 &&
        packet[0]==(byte)MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetPacketType.ApplicationMessage && packet.AsSpan(1).StartsWith(Magic);
    public static AdmissionMessage Decode(ReadOnlySpan<byte> data)
    {
        if (!data.StartsWith(Magic) || data.Length > 512 * 1024 + 4) throw new InvalidDataException("无效的联机控制报文。");
        var message = JsonSerializer.Deserialize<AdmissionMessage>(data[4..]) ?? throw new InvalidDataException("控制报文为空。");
        if (message.Protocol != 6 || message.CrewVersion != LanCrew.Plugin.Version)
            throw new InvalidDataException($"联机协议或模组版本不同：本机 6 / LAN Crew {LanCrew.Plugin.Version}，对端 {message.Protocol} / LAN Crew {LobbyDiagnostics.Field(message.CrewVersion)}。请统一安装同版并重启。");
        if(message.Operation is not ("info" or "reserve" or "names") || message.Name is not {Length:<=256} ||
            message.Adventure is not {Length:<=32} || message.EnvironmentHash is not {Length:<=64} ||
            message.Checkpoint is not {Length:<=64} ||
            message.Session is not {Length:<=64} || message.Revision is not {Length:<=128} || message.Token is not {Length:<=64} ||
            message.Error is not {Length:<=2048} || message.Capabilities?.Platform is not {Length:<=64} ||
            message.NativeMessages is not {Count:<=256} || message.Occupied is not {Count:<=8} ||
            message.Slots is not {Count:<=4} || message.Slots.Any(s=>s==null) || message.Names is not {Count:<=4})
            throw new InvalidDataException("联机资料格式无效或超限。");
        foreach(var (id,name) in message.Names)
            if (!ulong.TryParse(id,out var slot) || slot==0 || name is not {Length:>0 and <=24} || name.Any(char.IsControl))
                throw new InvalidDataException("角色名称无效。");
        return message;
    }
}

internal static class AdmissionIdentity
{
    internal static bool Guest(ulong person,ulong owner)=>owner>3000 && person>3000 && person!=owner;
    internal static bool Complete(IEnumerable<ulong> slots,IReadOnlyDictionary<ulong,ulong> people,ulong owner)
    {
        var guests=slots.Where(id=>id!=1).ToArray();
        return guests.Length is >=1 and <=3 && guests.Length==people.Count && guests.All(id=>id>1 && Guest(people.GetValueOrDefault(id),owner)) &&
            guests.Distinct().Count()==guests.Length && people.Values.Distinct().Count()==guests.Length;
    }
}

public sealed class SlotReservations(Func<DateTimeOffset>? clock = null)
{
    private readonly Dictionary<string, Grant> _grants = [];
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    public sealed record Grant(string Token, ulong Person, ulong Slot, string Name, DateTimeOffset Expires)
    {
        public PeerCapabilities Capabilities { get; init; } = new();
    }
    public void Expire()
    { foreach (var key in _grants.Where(p => p.Value.Expires <= _clock()).Select(p => p.Key).ToArray()) _grants.Remove(key); }
    public Grant Reserve(ulong person, ulong slot, string name, IEnumerable<ulong> occupied, PeerCapabilities? capabilities = null)
    {
        Expire();
        name = name.Trim();
        if (person <= 3000 || slot <= 1 || name.Length is 0 or > 24 || name.Any(char.IsControl))
            throw new InvalidDataException("身份、昵称或角色槽位无效。");
        // A repeated public player ID is not proof of possession of the issued token.
        if (occupied.Contains(slot) || _grants.Values.Any(g => g.Slot == slot || g.Person == person))
            throw new InvalidOperationException("该角色或玩家已有预留，请稍后刷新。未使用的预留将在 30 秒内失效。");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return _grants[token] = new Grant(token, person, slot, name, _clock().AddSeconds(30)) { Capabilities = capabilities ?? new() };
    }
    public Grant Consume(string token, ulong slot)
    {
        Expire();
        if (!_grants.TryGetValue(token, out var grant) || grant.Slot != slot)
            throw new InvalidOperationException("角色预留已过期或不属于此连接，请重新选择。");
        _grants.Remove(token);
        return grant;
    }
    public IEnumerable<ulong> ReservedSlots { get { Expire(); return _grants.Values.Select(g => g.Slot).ToArray(); } }
}
