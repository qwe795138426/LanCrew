using System.Buffers.Binary;
using System.Text;
using Sts2LanCoop.Core;

// Documentation-only addresses, never resolved or contacted. Shared by native-assembly and UI checks.
static class SyncResponseFixtures
{
    static readonly string TestNet=FixtureIp.V4(192,0,2,37);
    internal static readonly string Marker=$"secret-sync.invalid:65000 / {TestNet}:65001 / [2001:db8::37]:65002 token=secret-sync";
    internal static bool PrivateText(string text)=>text.Contains("secret-sync") || text.Contains(TestNet) || text.Contains("2001:db8::37");
    internal static SyncProfile Profile()=>new(){Game="v0.115.0",Session="new-room",Revision="fixture-revision",Mods=[
        new(){Id=ModSyncRules.CoreId,Name="LAN Crew",Version="0.8.18",Fingerprint="fixture",Loaded=true},
        new(){Id="NetFixture",Name="网络夹具",Version="1.0.0",Gameplay=true,Loaded=true,Fingerprint="fixture-addon",Unavailable=Marker}]};
    internal static byte[] ProfileBody(string kind)=>kind switch{
        "body-json-path"=>Encoding.UTF8.GetBytes($"{{\"Game\":\"v0.115.0\",\"Mods\":[{{\"Id\":\"LanCrew\",\"Unavailable\":\"{Marker}\",\"{Marker}\":"),
        "body-json-type"=>Encoding.UTF8.GetBytes($"{{\"Game\":\"v0.115.0\",\"Mods\":[{{\"Id\":\"LanCrew\",\"Unavailable\":{{\"{Marker}\":false}}}}]}}"),
        _=>System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Profile())};
    internal static byte[] Packet(SyncMessage request,string kind)
    {
        var response=request with{Error=Marker};
        if(kind=="pending-error")response=response with{Operation="pending"};
        if(kind=="id")response=response with{RequestId=request.RequestId+1};
        var packet=SyncTransferWire.Encode(response);
        if(kind=="header"){packet[3]=255;return packet;}
        if(kind is not ("json-type" or "json-path"))return packet;
        var json=Encoding.UTF8.GetBytes(kind=="json-type"
            ? $"{{\"RequestId\":{request.RequestId},\"Error\":{{\"{Marker}\":false}}}}"
            : $"{{\"RequestId\":{request.RequestId},\"Error\":\"{Marker}\",\"{Marker}\":");
        var malformed=new byte[8+json.Length];packet.AsSpan(0,4).CopyTo(malformed);
        BinaryPrimitives.WriteInt32BigEndian(malformed.AsSpan(4,4),json.Length);json.CopyTo(malformed,8);
        return malformed;
    }
}
