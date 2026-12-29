using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sts2LanCoop.Core;

public sealed record ReloadFrame
{
    [JsonRequired] public int Version { get; init; } = 3;
    public int Safety { get; init; }
    public bool AllowDiverged { get; init; }
    public string State { get; init; } = "";
    public string Ending { get; init; } = "";
    public string Operation { get; init; } = "";
    public string Session { get; init; } = "";
    public string Request { get; init; } = "";
    public string RunId { get; init; } = "";
    public string Revision { get; init; } = "";
    public string Digest { get; init; } = "";
    public string Detail { get; init; } = "";
    public ulong Epoch { get; init; }
    public int Length { get; init; }
    public int Index { get; init; }
    public byte[] Data { get; init; } = [];
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public ulong[] Slots { get; init; } = [];
}

public static class ReloadWire
{
    private static readonly byte[] Magic = [0xF4, 0x53, 0x4C, 0x31];
    public const int ChunkSize = 16384;
    public const int MaximumSaveBytes = 16 * 1024 * 1024;
    public static bool Matches(ReadOnlySpan<byte> bytes) => bytes.StartsWith(Magic);
    public static byte[] Encode(ReloadFrame frame)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (bytes.Length > 32768) throw new InvalidDataException("快速SL报文过大。");
        return [..Magic, ..bytes];
    }
    // Same version-3 JSON wire. Write the slice directly to the final frame,
    // without an intermediate chunk array or a second copy of the JSON body.
    internal static byte[] EncodeChunk(ReloadFrame description, int index, ReadOnlySpan<byte> data)
    {
        if (data.Length is <1 or >ChunkSize || index<0 || index>=MaximumSaveBytes/ChunkSize ||
            description.Session.Length!=32 || description.Request.Length!=32 || description.Version!=3 ||
            !Guid.TryParseExact(description.Session,"N",out _) || !Guid.TryParseExact(description.Request,"N",out _))
            throw new InvalidDataException("无效 SL 分块。");
        Span<byte> header=stackalloc byte[256];
        if(!System.Text.Unicode.Utf8.TryWrite(header,System.Globalization.CultureInfo.InvariantCulture,
            $"{{\"Version\":3,\"Operation\":\"chunk\",\"Session\":\"{description.Session}\",\"Request\":\"{description.Request}\",\"Epoch\":{description.Epoch},\"Index\":{index},\"Data\":\"",out int length))
            throw new InvalidDataException("SL 分块头无效。");
        var result=new byte[Magic.Length+length+System.Buffers.Text.Base64.GetMaxEncodedToUtf8Length(data.Length)+2];
        Magic.CopyTo(result,0);
        header[..length].CopyTo(result.AsSpan(4));
        System.Buffers.Text.Base64.EncodeToUtf8(data,result.AsSpan(4+length),out _,out _);
        result[^2]=(byte)'"';result[^1]=(byte)'}';
        return result;
    }
    public static ReloadFrame Decode(byte[] bytes)
    {
        if (!Matches(bytes) || bytes.Length > 32772) throw new InvalidDataException("无效快速SL报文。");
        var frame = JsonSerializer.Deserialize<ReloadFrame>(bytes.AsSpan(4)) ?? throw new InvalidDataException("SL报文为空。");
        if (frame.Version != 3 || frame.Ending is not {Length:<=32} || frame.Data is not {Length:<=ChunkSize} ||
            frame.Slots is not {Length:<=4} || frame.Detail is not {Length:<=500} || frame.Operation is not {Length:>0 and <=40} ||
            frame.Session is not {Length:<=64} || frame.Request is not {Length:<=64} || frame.RunId is not {Length:<=1024} ||
            frame.State is not {Length:<=64} || frame.Safety is <0 or >1 || frame.Revision is not {Length:<=128} || frame.Digest is not {Length:<=64} ||
            (frame.Operation=="chunk" ? frame.Data.Length==0 || frame.Index<0 || frame.Index>=MaximumSaveBytes/ChunkSize : frame.Data.Length!=0))
            throw new InvalidDataException("快速SL协议不兼容或数据超限。");
        return frame;
    }
}

public sealed class ReloadDownload
{
    private readonly byte[] _bytes;
    private readonly bool[] _received;
    private int _receivedChunks;
    internal int Percent => _receivedChunks*100/_received.Length;
    private readonly string _digest;
    private bool _sealed;
    public ReloadDownload(int length, string digest)
    {
        if (length is <= 0 or > ReloadWire.MaximumSaveBytes || digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("SL存档长度或摘要无效。");
        _bytes = new byte[length]; _digest = digest;
        _received = new bool[(length + ReloadWire.ChunkSize - 1) / ReloadWire.ChunkSize];
    }
    public void Add(int index, byte[] data)
    {
        if (_sealed || index < 0 || index >= _received.Length || data.Length != Math.Min(ReloadWire.ChunkSize, _bytes.Length - index * ReloadWire.ChunkSize))
            throw new InvalidDataException("SL存档分块不完整。");
        var target = _bytes.AsSpan(index * ReloadWire.ChunkSize, data.Length);
        if (_received[index])
        {
            if (!target.SequenceEqual(data)) throw new InvalidDataException("SL存档重复分块不一致。");
            return;
        }
        data.CopyTo(target); _received[index] = true; _receivedChunks++;
    }
    private bool DigestMatches()
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        Span<char> hex = stackalloc char[SHA256.HashSizeInBytes * 2];
        SHA256.HashData(_bytes, hash);
        return Convert.TryToHexString(hash, hex, out int written) &&
            MemoryExtensions.Equals(hex[..written], _digest, StringComparison.OrdinalIgnoreCase);
    }
    // Seal on the network thread before handing sole ownership to the verifier.
    internal Task<byte[]> VerifyAsync(CancellationToken stop)
    {
        if (_sealed || Array.IndexOf(_received,false)>=0) throw new InvalidDataException("SL存档未收齐或已提交。");
        _sealed=true;
        return Task.Run(()=>{
            if(!DigestMatches())
                throw new InvalidDataException("SL存档校验失败。");
            stop.ThrowIfCancellationRequested();
            return _bytes;
        },stop);
    }
    public byte[] Complete()
    {
        if (_received.Any(value => !value) || !DigestMatches())
            throw new InvalidDataException("SL存档未收齐或校验失败。");
        return (byte[])_bytes.Clone();
    }
}

public static class GameEpochWire
{
    private static readonly byte[] Magic = [0xF5, 0x4C, 0x41, 0x4E];
    internal const int PacketHeader=13;
    internal static byte[] WrapPacket(byte type, ulong epoch, ReadOnlySpan<byte> data)
    {
        var packet=new byte[data.Length+PacketHeader];packet[0]=type;Magic.CopyTo(packet,1);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(5,8),epoch);data.CopyTo(packet.AsSpan(PacketHeader));return packet;
    }
    public static byte[] Wrap(ulong epoch, byte[] data)
    {
        var bytes = new byte[12 + data.Length]; Magic.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(4, 8), epoch); data.CopyTo(bytes, 12); return bytes;
    }
    public static bool TryRead(ulong epoch, byte[] bytes, out byte[] payload)
    {
        payload = [];
        if (bytes.Length < 12 || !bytes.AsSpan().StartsWith(Magic) || BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(4,8)) != epoch) return false;
        payload = bytes[12..]; return true;
    }
}

public sealed record ReloadShortcut(int FunctionKey, bool Ctrl, bool Alt, bool Shift)
{
    public static ReloadShortcut?[] ValidateSet(params string[] values)
    {
        var bindings=values.Select(Parse).ToArray();
        var enabled=bindings.OfType<ReloadShortcut>().ToArray();
        if(enabled.Distinct().Count()!=enabled.Length || enabled.Any(b=>b.Alt && b.FunctionKey==4))
            throw new InvalidDataException("快捷键冲突：SL、重开与聊天快捷键须使用不同组合，不能使用 Alt+F4。");
        return bindings;
    }
    public static ReloadShortcut? Parse(string value)
    {
        if (value==null)throw new InvalidDataException("快捷键不能为空，请填写 off 关闭。");
        if (value.Trim().Equals("off", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = value.Trim().ToUpperInvariant().Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Distinct().Count() != parts.Length ||
            !parts[^1].StartsWith('F') || !int.TryParse(parts[^1][1..], out var key) || key is < 1 or > 12 ||
            parts[..^1].Any(p => p is not ("CTRL" or "ALT" or "SHIFT")))
            throw new InvalidDataException("快捷键请填写Ctrl+F8一类的F1–F12组合，或off关闭。");
        return new(key, parts.Contains("CTRL"), parts.Contains("ALT"), parts.Contains("SHIFT"));
    }
}
