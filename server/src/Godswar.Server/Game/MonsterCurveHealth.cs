using System.Buffers.Binary;
using Godswar.Server.Application.World;

namespace Godswar.Server.Game;

/// <summary>MONSTER-CURVES: the runtime HP of a spawn-row monster = its packet HP times the map's HP curve.</summary>
internal static class MonsterCurveHealth
{
    public static uint Maximum(CapturedMonsterSpawn definition) =>
        MonsterCurves.SpawnHealth(definition, BinaryPrimitives.ReadUInt32LittleEndian(definition.Packet.AsSpan(24, 4)));

    /// <summary>A packet whose current HP equals its maximum stays full; otherwise the same factor scales both.</summary>
    public static uint Current(CapturedMonsterSpawn definition)
    {
        var current = BinaryPrimitives.ReadUInt32LittleEndian(definition.Packet.AsSpan(20, 4));
        var maximum = BinaryPrimitives.ReadUInt32LittleEndian(definition.Packet.AsSpan(24, 4));
        var scaledMaximum = MonsterCurves.SpawnHealth(definition, maximum);
        if (scaledMaximum == maximum) return current;
        if (current >= maximum) return scaledMaximum;
        return (uint)Math.Clamp((ulong)current * scaledMaximum / Math.Max(1u, maximum), current == 0 ? 0ul : 1ul, scaledMaximum);
    }
}
