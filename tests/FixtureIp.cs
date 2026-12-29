// Construct synthetic network boundaries from octets; never read adapter or user data.
internal static class FixtureIp
{
    internal static string V4(byte a, byte b, byte c, byte d) => new System.Net.IPAddress(new byte[]{a,b,c,d}).ToString();
    internal static readonly string Lan = V4(192,168,1,50);
    internal static readonly string Wan = V4(203,0,113,24); // TEST-NET-3
}
