using System.Buffers.Binary;

namespace Godswar.Server.Packets;

internal static partial class PacketBuilder
{
    internal static byte[] WonderlandPlayerDeath(uint playerObjectId)
    {
        // Installed Origin's MSG_DEAD (10027) opens the local revival dialog.
        // Its five optional reward recipients must be -1 so a player death
        // cannot overwrite experience or talent projections. Opcode 10018
        // loads a scene for the local object and must not be used here.
        var packet = new byte[116];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort)packet.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), MonsterDeathRewardOpcode);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), playerObjectId);
        for (var index = 0; index < 5; index++)
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8 + index * 4), -1);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(108), -1);
        return packet;
    }

    /// <summary>
    /// KILL-REPUTATION (W58): the killer's copy of a player death. The client's kill branch (GodsWar.exe 0x4DEDB1)
    /// runs when wire 108 is its own object id and wire 112 is not 0: it adds wire 112 to the Reputation row
    /// (GameData+0x294) and prints "Defeat hostile faction's [victim] ... Obtain N Reputation points". The five
    /// reward slots stay -1 (filling one would overwrite EXP and talent values).
    /// </summary>
    internal static byte[] WonderlandPlayerDeath(uint playerObjectId, uint killerObjectId, int reputationGained)
    {
        var packet = WonderlandPlayerDeath(playerObjectId);
        if (reputationGained > 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(108), killerObjectId);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(112), reputationGained);
        }
        return packet;
    }
}
