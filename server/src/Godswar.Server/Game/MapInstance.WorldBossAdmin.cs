namespace Godswar.Server.Game;

// IG3: GM world-boss controls, called only through this map's world owner (GameSessionRegistry.WorldBossAdmin).
internal sealed partial class MapInstance
{
    public bool ScheduleMonsterRespawn(uint objectId, DateTimeOffset respawnAt)
    {
        lock (_monsterRuntimeGate)
        {
            return _monsterRuntime?.TryScheduleRespawn(objectId, respawnAt) ?? false;
        }
    }

    public bool RetireMonsterForRespawn(uint objectId)
    {
        lock (_monsterRuntimeGate)
        {
            return _monsterRuntime?.TryRetireForRespawn(objectId) ?? false;
        }
    }
}
