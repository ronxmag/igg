using Godswar.Server.Application.Rates;
using Godswar.Server.Game;

namespace Godswar.Server.ProtocolChecks;

// MR4: the four bosses' 2008 respawn times are hot settings (minutes); other bosses keep the published interval; 0 = standard.
internal static class WorldBossRespawnChecks
{
    public const string CheckName = "MR4: per-boss respawn minutes (2008 timers) override the published interval, hot";

    public static Task RunAsync()
    {
        try
        {
            var catalog = WorldBossCatalog.Create(
            [
                new WorldBossDefinition(3, "Parnitha_1", "A_boss_boar_001", "Boar King Tomas"),
                new WorldBossDefinition(18, "Megara_All", "A_boss_mage_018", "Lord Barryonyx"),
                new WorldBossDefinition(20, "Oracle_of_Delphi_All", "A_boss_long_005", "Hydra Lord Xausa")
            ], TimeSpan.FromHours(12));
            var ordinary = TimeSpan.FromMinutes(5);
            ServerRates.ResetToDefaults();
            Check.Equal(TimeSpan.FromHours(3), catalog.ResolveRespawnInterval(3, "A_boss_boar_001", ordinary), "Tomas 3 h (2008)");
            Check.Equal(TimeSpan.FromMinutes(390), catalog.ResolveRespawnInterval(18, "A_boss_mage_018", ordinary), "Barryonyx 6.5 h (2008)");
            Check.Equal(TimeSpan.FromHours(12), catalog.ResolveRespawnInterval(20, "A_boss_long_005", ordinary), "Xausa keeps 12 h");
            Check.Equal(ordinary, catalog.ResolveRespawnInterval(3, "A_normal_boar_001", ordinary), "a normal monster on map 3 unchanged");
            ServerRates.Install(ServerRatesSnapshot.Create([KeyValuePair.Create("world_boss.respawn_minutes_map_3", 45m),
                KeyValuePair.Create("world_boss.respawn_minutes_map_18", 0m)], 1, DateTimeOffset.UtcNow, "check", "test"));
            Check.Equal(TimeSpan.FromMinutes(45), catalog.ResolveRespawnInterval(3, "A_boss_boar_001", ordinary), "hot: 45 minutes");
            Check.Equal(TimeSpan.FromHours(12), catalog.ResolveRespawnInterval(18, "A_boss_mage_018", ordinary), "0 = the standard time");
            foreach (var s in WorldBossRespawn.Settings)
                Check.Equal(s.Minutes, ServerRateCatalog.Get(s.Key).DefaultValue, "default " + s.Key);
        }
        finally
        {
            ServerRates.ResetToDefaults();
        }
        return Task.CompletedTask;
    }
}
