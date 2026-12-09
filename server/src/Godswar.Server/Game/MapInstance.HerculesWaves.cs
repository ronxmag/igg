using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Domain.World.Instances;

namespace Godswar.Server.Game;

// HERCULES-WAVES (the admin 2026-11-26): the Trials of Hercules waves ride on the ROUND3 runtime-spawn overlay. The overlay
// itself refuses dungeon maps (WorldRuntimeSpawnRefusal); this is the one narrow way in: map 210 exact-instance runs,
// whose monster runtime is the plain generated roster (no Atlantis / Wonderland / Medusa owner).
internal sealed partial class MapInstance
{
    // Review fix: the wave numbers this map already spawned, guarded by _monsterRuntimeGate. A registry call that timed
    // out still runs here later; the next tick's retry must find the wave out instead of spawning it a second time.
    private readonly HashSet<int> _herculesReleasedWaves = [];

    // W52: the runtime object ids of each released wave, guarded by _monsterRuntimeGate (for "is this wave all dead").
    private readonly Dictionary<int, uint[]> _herculesWaveObjectIds = [];

    /// <summary>
    /// W52: how many monsters of a released wave are still alive. A retired corpse (gone from the roster) counts as dead.
    /// Asked by the run tick to time the next wave; an unknown wave number is 0.
    /// </summary>
    internal int HerculesWaveAliveCount(int number)
    {
        lock (_monsterRuntimeGate)
        {
            if (_monsterRuntime is null || !_herculesWaveObjectIds.TryGetValue(number, out var ids))
            {
                return 0;
            }
            return ids.Count(id => _monsterRuntime.TryGetSnapshot(id, out var snapshot) && snapshot.IsAlive);
        }
    }

    /// <summary>Why this map cannot take a Hercules wave now, or null.</summary>
    private string? HerculesWaveRefusal()
    {
        if (MapId != HerculesTrialPolicy.MapId || InstanceKind == InstanceKind.OpenWorld)
        {
            return "not a Trials of Hercules run";
        }
        if (_atlantisMonsters is not null || _wonderlandMonsters is not null ||
            _medusaInstanceOwner is not null || _medusaMonsterAttachment is not null)
        {
            return "map runtime is owned by another instance";
        }
        if (_monsterRuntime is null)
        {
            return "map monsters are not initialised yet";
        }
        if (_worldRuntimeSpawns is not null && !ReferenceEquals(_monsterRuntime, _worldRuntimeSpawns) &&
            !ReferenceEquals(_monsterRuntime, _worldRuntimeSpawns.Base))
        {
            return "map monster runtime was replaced";
        }
        return null;
    }

    /// <summary>
    /// Releases one wave: a copy of each source layout monster (same template, level, HP, position and facing),
    /// each with a fresh runtime object id, never respawning, alive for <paramref name="lifetime"/>, rolling its
    /// template's own loot table (the map-210 area table when there is one). All or nothing.
    /// </summary>
    internal bool TryReleaseHerculesWave(
        HerculesWaveDefinition wave,
        TimeSpan lifetime,
        DateTimeOffset now,
        out IReadOnlyList<CapturedMonsterSpawn> released,
        out string refusal)
    {
        ArgumentNullException.ThrowIfNull(wave);
        released = [];
        if (lifetime <= TimeSpan.Zero)
        {
            refusal = "run time is over";
            return false;
        }
        lock (_membershipGate)
        {
            lock (_monsterRuntimeGate)
            {
                if (HerculesWaveRefusal() is { } notHere)
                {
                    refusal = notHere;
                    return false;
                }
                if (_herculesReleasedWaves.Contains(wave.Number))
                {
                    refusal = "already released";
                    return true; // idempotent: released stays empty, the caller records the wave as out
                }

                var overlay = _worldRuntimeSpawns ??= new WorldRuntimeSpawnOverlay(_monsterRuntime!, CampOfCharacter);
                var roster = overlay.Base.Snapshot();
                var taken = roster.Select(static monster => monster.ObjectId)
                    .Concat(_npcCatalogDefinitions.Select(static npc => npc.ObjectId))
                    .Concat(_sessions.Values.Select(static context => context.ObjectId))
                    .ToHashSet();
                var spec = new WorldRuntimeSpawnSpec(0, false, lifetime, [],
                    $"{HerculesTrialPolicy.WaveSource}:{wave.Number}",
                    OwnerLimit: HerculesTrialPolicy.MaximumWaveMonsters,
                    RollTemplateTable: true);
                var group = new List<(IMonsterMapRuntime Runtime, WorldRuntimeSpawnSpec Spec)>();
                var definitions = new List<CapturedMonsterSpawn>();
                foreach (var sourceId in wave.SourceObjectIds)
                {
                    var source = roster.FirstOrDefault(monster => monster.ObjectId == sourceId)?.Definition;
                    if (source is null)
                    {
                        refusal = $"layout monster {sourceId} is not on this map";
                        return false;
                    }
                    if (!overlay.TryAllocateObjectId(taken, now, out var objectId))
                    {
                        refusal = "no free object id";
                        return false;
                    }
                    taken.Add(objectId);
                    try
                    {
                        var packet = source.Packet.ToArray();
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), objectId);
                        var definition = new CapturedMonsterSpawn(source.MapId, source.SceneKey, source.TemplateKey,
                            source.DisplayName, objectId, source.X, source.Z, packet);
                        definition.Validate(MapId);
                        var runtime = MonsterMapRuntimeFactory.Create(_monsterRuntimeMode, MapId, [definition], now,
                            respawnPolicy: MonsterRespawnPolicy.Never, monsterCombatProfiles: _monsterCombatProfiles);
                        group.Add((runtime, spec));
                        definitions.Add(definition);
                    }
                    catch (Exception error) when (error is ArgumentException or InvalidDataException or
                        InvalidOperationException or OverflowException)
                    {
                        refusal = $"wave monster rejected: {error.Message}";
                        return false;
                    }
                }

                if (definitions.Any(definition => _npcCatalogDefinitions.Any(npc => npc.ObjectId == definition.ObjectId) ||
                        _sessions.Values.Any(context => context.ObjectId == definition.ObjectId)))
                {
                    refusal = "object id collides with an NPC or player";
                    return false;
                }
                if (!overlay.TryAttachGroup(group, now, out refusal))
                {
                    return false;
                }
                _monsterRuntime = overlay;
                _herculesReleasedWaves.Add(wave.Number);
                _herculesWaveObjectIds[wave.Number] = [.. definitions.Select(static definition => definition.ObjectId)];
                released = definitions;
                foreach (var definition in definitions)
                {
                    Console.WriteLine($"[hercules] wave {wave.Number} spawned object={definition.ObjectId} " +
                        $"template={definition.TemplateKey} level={definition.Tier} " +
                        $"x={definition.X:F1} z={definition.Z:F1} lifetime={lifetime.TotalMinutes:F1}m");
                }
                return true;
            }
        }
    }
}
