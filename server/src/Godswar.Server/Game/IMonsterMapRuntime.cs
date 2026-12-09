using Godswar.Server.State;

namespace Godswar.Server.Game;

internal interface IMonsterMapRuntime
{
    byte MapId { get; }

    int Count { get; }

    IReadOnlyList<MonsterRuntimeSnapshot> Snapshot();

    bool TryGetSnapshot(
        uint objectId,
        out MonsterRuntimeSnapshot snapshot);

    bool TryApplyDamage(
        uint objectId,
        uint damage,
        int? attackerCharacterId,
        uint? expectedSpawnGeneration,
        DateTimeOffset now,
        out MonsterDamageResult result);

    bool TryApplyPeriodicDamage(
        uint objectId,
        uint damage,
        int sourceCharacterId,
        uint expectedSpawnGeneration,
        DateTimeOffset now,
        out MonsterDamageResult result);

    bool TrySetMovementSpeedBasisPoints(
        uint objectId,
        uint expectedSpawnGeneration,
        int speedBasisPoints);

    bool TrySetCorpseDespawnAt(
        uint objectId,
        uint expectedSpawnGeneration,
        DateTimeOffset? despawnAt);

    bool TryApplyStun(
        uint objectId,
        int attackerCharacterId,
        TimeSpan duration,
        uint? expectedSpawnGeneration,
        DateTimeOffset now,
        out MonsterStunResult result);

    bool TryApplyControl(uint objectId, int attackerCharacterId,
        HostileStatusEffectDefinition definition, uint expectedSpawnGeneration,
        DateTimeOffset now, out MonsterControlResult result);

    void ClearAggroForCharacter(
        int characterId,
        DateTimeOffset now);

    void ClearAggroForCharacterStateOnly(
        int characterId,
        DateTimeOffset now);

    MonsterRuntimeTick Advance(
        DateTimeOffset now,
        IReadOnlyList<MonsterCombatTarget>? combatTargets = null);

    // IG3 (the admin 25 Nov, "options to refresh/respawn a world boss"): GM world-boss controls from the editor. Only timed
    // monsters take part; runtimes that never host a world boss keep these defaults.
    /// <summary>A dead timed monster returns at <paramref name="respawnAt"/> (its corpse leaves no later than that).</summary>
    bool TryScheduleRespawn(uint objectId, DateTimeOffset respawnAt) => false;

    /// <summary>A live timed monster drops its aggro and is retired by the next tick, which brings a fresh, full-health
    /// generation back at home through the normal spawn path (the same path as a leashed monster).</summary>
    bool TryRetireForRespawn(uint objectId) => false;
}
