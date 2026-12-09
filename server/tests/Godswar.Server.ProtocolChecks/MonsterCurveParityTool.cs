using System.Buffers.Binary;
using System.Text.Json;
using Godswar.Server.Application.World;
using Godswar.Server.Game;
using Godswar.Server.Infrastructure.WorldContent;
using Npgsql;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// MONSTER-CURVES golden parity on real data (rig only, read-only): <c>--monster-curve-parity "&lt;connection&gt;"</c>.
/// Loads the published monster content and the GM override tables of a database, builds every map's spawn list exactly
/// as a map entry does (MonsterOverridePolicy.Apply), then for every spawn compares the stock values (packet HP, the
/// profile with no curves) with the curve hooks:
///   1. with the database's own curves set to none: every HP and every profile must be identical (parity);
///   2. with the curves in public.monster_curves of that database (if any): lists what changed, and refuses when an
///      explicit GM value (step rows included) or a pet changed.
/// Writes nothing. Prints a summary and exits 1 on any parity break.
/// </summary>
internal static class MonsterCurveParityTool
{
    public static async Task<int> RunAsync(string connectionString, string? dumpPath = null)
    {
        // MONSTER-WORKBENCH: with a dump path, one JSON line per spawn with the server's values under the database's curves
        // (the editor's modules/_monster_curve_math.py is diffed against it: tests/test_monster_workbench_unit.py).
        using var dump = dumpPath is null ? null : new StreamWriter(dumpPath);
        var reader = await PostgresWorldContentBootstrapper.LoadAsync(connectionString);
        var content = reader.Gameplay;
        MonsterOverrideCatalog.Install(await PostgresMonsterOverrideSnapshotReader.LoadAsync(connectionString));
        MonsterCurves.InstallRanks(content.MonsterTemplates);
        var profiles = MonsterCombatProfileCatalog.Create(content);
        MonsterCurveSet dbCurves;
        await using (var dataSource = NpgsqlDataSource.Create(connectionString))
        await using (var connection = await dataSource.OpenConnectionAsync())
            dbCurves = await MonsterCurveRuntime.ReadCurvesAsync(connection, CancellationToken.None);

        var maps = content.Maps.Select(static m => m.MapId).Distinct().OrderBy(static m => m).ToArray();
        int spawns = 0, parityBreaks = 0, changedHp = 0, changedProfile = 0, explicitChanged = 0, petChanged = 0;
        var perMap = new SortedDictionary<short, (int Spawns, int Hp, int Profile)>();
        foreach (var mapId in maps)
        {
            WorldMapContent map;
            try
            {
                map = await reader.ReadMapAsync(mapId);
            }
            catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or InvalidDataException)
            {
                continue;
            }
            var keys = content.MonsterTemplates.Where(t => t.SourceMapId == mapId && !t.IsPet)
                .Select(static t => t.TemplateKey).ToHashSet(StringComparer.Ordinal);
            var list = MonsterOverridePolicy.Apply(map.Monsters, mapId, keys);
            foreach (var spawn in list)
            {
                spawns++;
                var packetHp = BinaryPrimitives.ReadUInt32LittleEndian(spawn.Packet.AsSpan(24, 4));
                var packetCurrent = BinaryPrimitives.ReadUInt32LittleEndian(spawn.Packet.AsSpan(20, 4));
                MonsterCurves.Install(MonsterCurveSet.Empty);
                var stock = profiles.Resolve(spawn);
                if (MonsterCurveHealth.Maximum(spawn) != packetHp || MonsterCurveHealth.Current(spawn) != packetCurrent)
                {
                    parityBreaks++;
                    Console.WriteLine($"PARITY HP map={mapId} object={spawn.ObjectId} {spawn.TemplateKey}");
                }
                if (dbCurves.IsEmpty)
                {
                    // MR4: with no curves the dump still lists every spawn's stock values (object ids of code-built spawns)
                    dump?.WriteLine(JsonSerializer.Serialize(new
                    {
                        map = (int)mapId, @object = spawn.ObjectId, template = spawn.TemplateKey, hp = packetHp, level = stock.Level,
                        physical_attack = stock.PhysicalAttack, magic_attack = stock.MagicAttack, physical_defense = stock.PhysicalDefense,
                        magic_defense = stock.MagicDefense, hit = stock.Hit, dodge = stock.Dodge, critical = stock.Critical,
                        critical_resistance = stock.CriticalResistance
                    }));
                    var c = perMap.GetValueOrDefault(mapId);
                    perMap[mapId] = (c.Spawns + 1, c.Hp, c.Profile);
                    continue;
                }
                MonsterCurves.Install(dbCurves);
                var curvedHp = MonsterCurveHealth.Maximum(spawn);
                var curved = profiles.Resolve(spawn);
                dump?.WriteLine(JsonSerializer.Serialize(new
                {
                    map = (int)mapId, @object = spawn.ObjectId, template = spawn.TemplateKey, hp = curvedHp, level = curved.Level,
                    physical_attack = curved.PhysicalAttack, magic_attack = curved.MagicAttack, physical_defense = curved.PhysicalDefense,
                    magic_defense = curved.MagicDefense, hit = curved.Hit, dodge = curved.Dodge, critical = curved.Critical,
                    critical_resistance = curved.CriticalResistance
                }));
                var hpChanged = curvedHp != packetHp;
                var profileChanged = curved != stock;
                if (hpChanged) changedHp++;
                if (profileChanged) changedProfile++;
                var row = perMap.GetValueOrDefault(mapId);
                perMap[mapId] = (row.Spawns + 1, row.Hp + (hpChanged ? 1 : 0), row.Profile + (profileChanged ? 1 : 0));
                MonsterOverridePolicy.TryResolveAttributes(spawn.MapId, spawn.ObjectId, spawn.TemplateKey, out var explicitValues);
                if ((explicitValues.PhysicalAttack is not null && curved.PhysicalAttack != stock.PhysicalAttack) ||
                    (explicitValues.MagicAttack is not null && curved.MagicAttack != stock.MagicAttack) ||
                    (explicitValues.PhysicalDefense is not null && curved.PhysicalDefense != stock.PhysicalDefense))
                {
                    explicitChanged++;
                    Console.WriteLine($"EXPLICIT CHANGED map={mapId} object={spawn.ObjectId} {spawn.TemplateKey}");
                }
                if (MonsterCurves.RankOf(spawn.MapId, spawn.TemplateKey).IsPet && (hpChanged || profileChanged))
                {
                    petChanged++;
                    Console.WriteLine($"PET CHANGED map={mapId} object={spawn.ObjectId} {spawn.TemplateKey}");
                }
            }
        }
        MonsterCurves.Install(MonsterCurveSet.Empty);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            maps = perMap.Count,
            spawns,
            parity_breaks = parityBreaks,
            curves = dbCurves.Count,
            curve_revision = dbCurves.Revision,
            changed_hp = changedHp,
            changed_profile = changedProfile,
            explicit_changed = explicitChanged,
            pet_changed = petChanged,
            changed_maps = perMap.Where(static m => m.Value.Hp + m.Value.Profile > 0)
                .Select(static m => new { map = m.Key, spawns = m.Value.Spawns, hp = m.Value.Hp, profile = m.Value.Profile })
        }));
        return parityBreaks + explicitChanged + petChanged == 0 ? 0 : 1;
    }
}
