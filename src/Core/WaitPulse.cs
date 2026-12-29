using System.Buffers.Binary;

namespace Sts2LanCoop.Core;

// Ephemeral UI state, never a receipt or a game action. Scope is the current host connection.
internal sealed class WaitPulse
{
    internal const int Size=45;
    internal const ulong Lease=4500;
    private ulong sequence, slot, next, epoch, until;
    private int clears;
    internal static bool Matches(ReadOnlySpan<byte> data)=>data.Length>=5 && data.StartsWith(AdmissionWire.Magic) && data[4]==0x57;

    internal byte[]? Send(string room,ulong generation,ulong waiting,ulong now)
    {
        if(waiting==slot && generation==epoch && now<next)return null;
        if(waiting==0 && slot!=0)clears=3;
        slot=waiting;epoch=generation;
        if(waiting==0 && clears==0)return null;
        if(!Guid.TryParseExact(room,"N",out var session))return null;
        if(waiting==0)clears--;else clears=0;
        next=now+(waiting==0?500UL:1500UL);
        var bytes=new byte[Size];
        AdmissionWire.Magic.CopyTo(bytes,0);bytes[4]=0x57;
        session.TryWriteBytes(bytes.AsSpan(5,16));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(21),generation);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(29),++sequence);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(37),waiting);
        return bytes;
    }
    internal void Receive(ReadOnlySpan<byte> data,string room,ulong generation,ulong local,ulong now)
    {
        if(data.Length!=Size || !Matches(data) || !Guid.TryParseExact(room,"N",out var session) ||
           new Guid(data.Slice(5,16))!=session || BinaryPrimitives.ReadUInt64LittleEndian(data[21..])!=generation)return;
        var serial=BinaryPrimitives.ReadUInt64LittleEndian(data[29..]);
        if(serial<=sequence)return;
        var target=BinaryPrimitives.ReadUInt64LittleEndian(data[37..]);
        if(target==1)return;
        sequence=serial;epoch=generation;slot=target==local?0:target;until=now+Lease;
    }
    internal ulong Current(ulong generation,ulong now)=>epoch==generation && now<until?slot:0;
}
