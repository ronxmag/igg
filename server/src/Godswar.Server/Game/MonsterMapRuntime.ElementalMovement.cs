namespace Godswar.Server.Game;

internal sealed partial class MonsterMapRuntime
{
    public bool TrySetMovementSpeedBasisPoints(
        uint objectId,
        uint expectedSpawnGeneration,
        int speedBasisPoints)
    {
        if (speedBasisPoints is <= 0 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(speedBasisPoints));
        }

        lock (_gate)
        {
            if (!_monsters.TryGetValue(objectId, out var monster) ||
                monster.SpawnGeneration != expectedSpawnGeneration)
            {
                return false;
            }

            monster.MovementSpeedBasisPoints = speedBasisPoints;
            return true;
        }
    }

    public bool TryScheduleRespawn(uint objectId, DateTimeOffset respawnAt) // IG3
    {
        lock (_gate)
        {
            if (!_monsters.TryGetValue(objectId, out var monster) || monster.IsAlive ||
                monster.RespawnPolicy != MonsterRespawnPolicy.Timed)
            {
                return false;
            }

            var at = respawnAt.ToUniversalTime();
            if (monster.IsSpawned && (monster.DespawnAt is null || monster.DespawnAt > at))
            {
                monster.DespawnAt = at;
            }

            monster.RespawnAt = at;
            return true;
        }
    }

    public bool TryRetireForRespawn(uint objectId) // IG3
    {
        lock (_gate)
        {
            if (!_monsters.TryGetValue(objectId, out var monster) || !monster.IsAlive || !monster.IsSpawned ||
                monster.RespawnPolicy != MonsterRespawnPolicy.Timed)
            {
                return false;
            }

            monster.AggroCharacterId = null;
            monster.FirstHitCharacterId = null;
            monster.DamageThreat = [];
            monster.RetireRequested = true;
            return true;
        }
    }

    public bool TrySetCorpseDespawnAt(
        uint objectId,
        uint expectedSpawnGeneration,
        DateTimeOffset? despawnAt)
    {
        lock (_gate)
        {
            // A player kill leaves the corpse spawned but dead with combat phase
            // None (ResetCombat), so the loot-driven corpse window must accept
            // any dead, still-spawned monster of the same generation.
            if (!_monsters.TryGetValue(objectId, out var monster) ||
                monster.SpawnGeneration != expectedSpawnGeneration ||
                monster.IsAlive ||
                !monster.IsSpawned)
            {
                return false;
            }

            monster.DespawnAt = despawnAt?.ToUniversalTime();
            return true;
        }
    }

    private static TimeSpan ElementalMovementInterval(
        MonsterRuntimeState monster)
    {
        var scale = Math.Clamp(
            monster.MovementSpeedBasisPoints,
            1,
            10_000);
        return TimeSpan.FromTicks(checked(
            (TickInterval.Ticks * 10_000L) / scale));
    }
}
