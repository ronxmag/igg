using System.Buffers.Binary;
using Godswar.Server.Ecs;
using Godswar.Server.Game;
using Godswar.Server.State;

namespace Godswar.Server.World.Components.Monsters;

/// <summary>
/// Converts the capture-backed persistence shape into typed simulation data.
/// Packet bytes stop at this boundary and are never read by monster systems.
/// </summary>
internal static class CapturedMonsterSpawnHydrator
{
    public static void RegisterComponents(EcsWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        world.RegisterComponent<MonsterIdentityComponent>();
        world.RegisterComponent<MonsterTransformComponent>();
        world.RegisterComponent<MonsterVitalsComponent>();
        world.RegisterComponent<MonsterMovementComponent>();
        world.RegisterComponent<MonsterCombatComponent>();
        world.RegisterComponent<MonsterLifecycleComponent>();
        world.RegisterComponent<MonsterRandomComponent>();
    }

    public static EntityId Hydrate(
        EcsWorld world,
        byte mapId,
        CapturedMonsterSpawn definition,
        DateTimeOffset initializedAt,
        TimeSpan corpseDespawnDelay,
        TimeSpan? ordinaryRespawnDelay,
        WorldBossRespawnState? activeWorldBossRespawn,
        Guid runtimeInstanceId,
        WorldBossCatalog worldBossCatalog,
        MonsterRespawnPolicy respawnPolicy = MonsterRespawnPolicy.Timed,
        // ROUND3: preserve explicit passive policy through ECS hydration.
        MonsterCombatProfileCatalog? monsterCombatProfiles = null,
        bool passive = false)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(worldBossCatalog);
        if (runtimeInstanceId == Guid.Empty)
        {
            throw new ArgumentOutOfRangeException(
                nameof(runtimeInstanceId));
        }

        ordinaryRespawnDelay = MonsterRespawnPolicyRules.ResolveOrdinaryDelay(
            respawnPolicy,
            corpseDespawnDelay,
            ordinaryRespawnDelay);
        MonsterRespawnPolicyRules.RejectTimedWorldBossConfiguration(
            respawnPolicy,
            mapId,
            [definition],
            activeWorldBossRespawn,
            worldBossCatalog);

        if (definition.MapId != mapId)
        {
            throw new ArgumentException(
                $"Monster {definition.ObjectId} belongs to map {definition.MapId}, not runtime map {mapId}.",
                nameof(definition));
        }

        var packet = definition.Packet;
        if (packet.Length < 44)
        {
            throw new ArgumentException(
                $"Monster {definition.ObjectId} appearance packet is too short.",
                nameof(definition));
        }

        var transform = new MonsterTransformComponent(
            definition.AppearanceX,
            BinaryPrimitives.ReadSingleLittleEndian(packet.AsSpan(32, 4)),
            definition.AppearanceZ,
            BinaryPrimitives.ReadSingleLittleEndian(packet.AsSpan(40, 4)));
        var vitals = new MonsterVitalsComponent(
            // MONSTER-CURVES: the map's HP curve on the packet HP (runtime only; the stored packet is untouched).
            Godswar.Server.Game.MonsterCurveHealth.Current(definition),
            Godswar.Server.Game.MonsterCurveHealth.Maximum(definition),
            spawnGeneration: 1);
        var lifecycle = new MonsterLifecycleComponent(
            corpseDespawnDelay,
            respawnPolicy == MonsterRespawnPolicy.Timed
                ? MonsterRespawnPolicyRules.ResolveRespawnInterval(
                    worldBossCatalog,
                    mapId,
                    definition.TemplateKey,
                    ordinaryRespawnDelay!.Value)
                : null,
            respawnPolicy);
        var random = new MonsterRandomComponent(
            MonsterEcsRandom.CreateSeed(mapId, definition.ObjectId));
        var attackRange = MonsterAttackRangePolicy.Resolve(
            (monsterCombatProfiles ?? MonsterCombatProfileCatalog.Empty)
            .Resolve(definition),
            // ROUND3: ordinary attacking actors retain positive reach validation.
            definition, passive);

        if (activeWorldBossRespawn is not null &&
            activeWorldBossRespawn.MapId == mapId &&
            activeWorldBossRespawn.RespawnAt > initializedAt &&
            string.Equals(
                activeWorldBossRespawn.BossTemplateKey,
                definition.TemplateKey,
                StringComparison.Ordinal))
        {
            vitals.CurrentHealth = 0;
            vitals.IsAlive = false;
            vitals.IsSpawned = false;
            lifecycle.RespawnAt = activeWorldBossRespawn.RespawnAt;
        }

        var movement = new MonsterMovementComponent
        {
            NextMovementAt = initializedAt +
                MonsterEcsRandom.NextIdleDelay(ref random),
            MovementSpeedBasisPoints = 10_000
        };

        var entity = world.CreateEntity();
        world.Add(
            entity,
            new MonsterIdentityComponent(
                definition,
                runtimeInstanceId,
                attackRange));
        world.Add(entity, transform);
        world.Add(entity, vitals);
        world.Add(entity, movement);
        world.Add(entity, new MonsterCombatComponent());
        world.Add(entity, lifecycle);
        world.Add(entity, random);
        return entity;
    }
}
