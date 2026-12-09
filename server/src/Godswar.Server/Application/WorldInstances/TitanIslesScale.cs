using System.Buffers.Binary;
using Godswar.Server.Domain.World.Content;

namespace Godswar.Server.Application.WorldInstances;

/// <summary>
/// ENDGAME: a Titans run's monster HP. The spawn rows hold the Trial HP; the run's difficulty multiplies the packet HP
/// (current and maximum) when the run's monsters are built. Unknown difficulty (not admitted yet): Trial, logged.
/// The packet level is held at 200: the 2.51 client draws no monster above Lv200 (rig, 26 Nov: Lv203-210 spawned
/// invisible and untargetable on map 41), so the spawn rows stay at 200 and difficulty comes from the stats.
/// </summary>
internal static class TitanIslesScale
{
    private const int LevelOffset = 12;
    internal const uint MaximumClientLevel = 200;
    private const int CurrentHealthOffset = 20;
    private const int MaximumHealthOffset = 24;

    public static CapturedMonsterSpawn NormalizeSpawn(TitanIslesDifficulty? difficulty, CapturedMonsterSpawn spawn)
    {
        if (spawn.MapId != TitanIslesPolicy.MapId || spawn.Packet.Length < MaximumHealthOffset + 4)
        {
            return spawn;
        }
        var packet = spawn.Packet.ToArray();
        var changed = false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(LevelOffset, 4)) > MaximumClientLevel)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(LevelOffset, 4), MaximumClientLevel);
            changed = true;
        }
        if (difficulty is null)
        {
            Console.WriteLine($"[titans] monsters built without a run difficulty object={spawn.ObjectId}: Trial HP");
        }
        else if (TitanIslesPolicy.HpPercent(difficulty) is var percent && percent != 100m)
        {
            var baseHp = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(MaximumHealthOffset, 4));
            var hp = TitanIslesPolicy.Scale(baseHp, percent);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(CurrentHealthOffset, 4), hp);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(MaximumHealthOffset, 4), hp);
            changed = true;
        }
        return changed ? spawn with { Packet = packet } : spawn;
    }
}
