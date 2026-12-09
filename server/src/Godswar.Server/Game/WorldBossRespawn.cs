namespace Godswar.Server.Game;

/// <summary>
/// MR4 (lead 25 Nov): per-boss respawn times as hot Server rates settings, for the four world bosses MR4 brings in with
/// their 2008 timers (Scene/*/Monster.ini RefreshTime). A boss whose map has a setting here respawns after that many
/// minutes (read at its death, so a change applies from its next death); every other boss keeps its published interval.
/// </summary>
internal static class WorldBossRespawn
{
    public static readonly (short MapId, string Key, string Boss, decimal Minutes)[] Settings =
    [
        (3, "world_boss.respawn_minutes_map_3", "Boar King Tomas", 180m),
        (15, "world_boss.respawn_minutes_map_15", "Centaur Shaikh Hailer", 360m),
        (18, "world_boss.respawn_minutes_map_18", "Lord Barryonyx", 390m),
        (19, "world_boss.respawn_minutes_map_19", "Giant Alcyoneus", 360m)
    ];

    public static TimeSpan? Override(short mapId)
    {
        foreach (var s in Settings)
        {
            if (s.MapId != mapId) continue;
            var minutes = Godswar.Server.Application.Rates.ServerRates.Current.Get(s.Key);
            return minutes > 0m ? TimeSpan.FromMinutes((double)Math.Clamp(minutes, 1m, 10_080m)) : null;
        }
        return null;
    }
}
