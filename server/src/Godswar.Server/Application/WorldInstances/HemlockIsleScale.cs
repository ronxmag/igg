using System.Buffers.Binary;
using Godswar.Server.Domain.World.Content;

namespace Godswar.Server.Application.WorldInstances;

/// <summary>
/// HEMLOCK: a Hemlock run's monster HP. The spawn rows hold the base HP; hemlock.hp_percent multiplies the packet HP
/// (current and maximum) when the run's monsters are built (read once per run, at the first member's entry).
/// </summary>
internal static class HemlockIsleScale
{
    private const int CurrentHealthOffset = 20;
    private const int MaximumHealthOffset = 24;

    public static CapturedMonsterSpawn NormalizeSpawn(CapturedMonsterSpawn spawn) =>
        NormalizeSpawn(spawn, HemlockIslePolicy.HpPercent);

    internal static CapturedMonsterSpawn NormalizeSpawn(CapturedMonsterSpawn spawn, decimal percent)
    {
        if (spawn.MapId != HemlockIslePolicy.MapId || spawn.Packet.Length < MaximumHealthOffset + 4 || percent == 100m)
        {
            return spawn;
        }
        var packet = spawn.Packet.ToArray();
        var hp = TitanIslesPolicy.Scale(BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(MaximumHealthOffset, 4)), percent);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(CurrentHealthOffset, 4), hp);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(MaximumHealthOffset, 4), hp);
        return spawn with { Packet = packet };
    }
}
