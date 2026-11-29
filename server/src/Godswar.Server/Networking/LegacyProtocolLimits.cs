namespace Godswar.Server.Networking;

internal static class LegacyProtocolLimits
{
    // Legacy packet headers carry an unsigned 16-bit total length. Keep the
    // reader aligned with that wire limit so long UTF-16 chat text (including
    // inserted item links) is not treated as a protocol violation.
    public const int MaxPacketLength = ushort.MaxValue;
}
