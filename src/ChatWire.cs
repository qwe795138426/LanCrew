using System.Buffers.Binary;
using System.Text;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Mod;
using Sts2LanCoop.Core;

namespace LanCrew;

// The sender is taken only from the authenticated transport slot, never from text.
internal static class ChatWire
{
    private static ReadOnlySpan<byte> Magic => [0xF6, 0x4C, 0x43, 2];
    private const int Header = 36;
    private static long _sequence;
    internal static INetGameService? Service => (INetGameService?)LanSession.HostedService ?? LanSession.ClientService;
    internal static readonly string[] QuickWords=ChatPhrases.Defaults;
    internal sealed class Inbox
    {
        private readonly Queue<(ulong Owner,ulong Number)> _recent=[];
        internal bool Accept(byte[] bytes,ulong sender,string room,ulong epoch)
        {
            if(!Valid(bytes,room,epoch))return false;
            var key=(sender,BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(28)));
            if(key.Item2==0 || _recent.Contains(key))return false;
            if(_recent.Count==96)_recent.Dequeue();
            _recent.Enqueue(key);return true;
        }
    }
    internal static bool Matches(ReadOnlySpan<byte> bytes) => bytes.StartsWith(Magic);
    internal static byte[] Encode(string room, ulong epoch, string text)
    {
        int size = Encoding.UTF8.GetByteCount(text);
        if (size is < 1 or > 420) throw new InvalidDataException("消息长度无效。");
        var bytes = new byte[Header + size];
        Magic.CopyTo(bytes);
        Guid.ParseExact(room, "N").TryWriteBytes(bytes.AsSpan(4));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(20), epoch);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(28),Interlocked.Increment(ref _sequence));
        Encoding.UTF8.GetBytes(text, bytes.AsSpan(Header));
        return bytes;
    }
    internal static bool Valid(byte[] bytes, string room, ulong epoch) =>
        bytes.Length is > Header and <= Header + 420 && Matches(bytes) &&
        Guid.TryParseExact(room, "N", out var id) && new Guid(bytes.AsSpan(4,16)) == id &&
        BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(20)) == epoch;
    internal static void Receive(INetGameService service, ulong sender, byte[] bytes)
    {
        if (QuickReload.DropOldTraffic || !LanSession.Active || !ReferenceEquals(service,Service))return;
        bool relay = service is NetHostGameService;
        if (relay ? sender == 1 || LanSession.HostedService?.NetHost?.ConnectedPeerIds.Contains(sender) != true
                  : sender != 1 || service is not NetClientGameService) return;
        if(Plugin.ChatInbox.Accept(bytes,sender,AdmissionTransport.Session,QuickReload.Epoch))
            Plugin.ReceiveChat(sender, relay, bytes.AsMemory(Header));
    }
    internal static bool Send(string text, bool host)
    {
        if (!LanSession.Active || QuickReload.DropOldTraffic || Service is not { IsConnected:true } service) return false;
        var bytes = Encode(AdmissionTransport.Session, QuickReload.Epoch, text);
        if (host && service is NetHostGameService server && ReferenceEquals(server,LanSession.HostedService) && server.NetHost is {} net)
        {
            if(!net.ConnectedPeerIds.Any())return false;
            foreach (var peer in net.ConnectedPeerIds.ToArray())
                net.SendMessageToClient(peer, bytes, bytes.Length, NetTransferMode.Reliable);
        }
        else if (!host && service is NetClientGameService client && client.NetClient is {} connection)
            connection.SendMessageToHost(bytes, bytes.Length, NetTransferMode.Reliable);
        else return false;
        return true;
    }
}
