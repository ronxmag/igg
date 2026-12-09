using Godswar.Server.Application.Rates;
using Godswar.Server.Game;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// PVP-FACTION (K, F1, 8 Dec 2026): the server now enforces the map PvP switches (pvp.open_world,
/// pvp.battlefields, pvp.event_cursed), which default to 0. Checks that hit across factions on a field map turn
/// them on, as live has them, for their own duration.
/// </summary>
internal static class PvpFactionTestRates
{
    public static IDisposable FactionPvpOn()
    {
        ServerRates.Install(ServerRatesSnapshot.Create(
            [
                KeyValuePair.Create(FactionPvpRules.OpenWorldKey, 1m),
                KeyValuePair.Create(FactionPvpRules.BattlefieldsKey, 1m),
                KeyValuePair.Create(FactionPvpRules.EventCursedKey, 1m),
            ],
            1, DateTimeOffset.UtcNow, "check", "pvp-faction"));
        return new Reset();
    }

    private sealed class Reset : IDisposable
    {
        public void Dispose() => ServerRates.ResetToDefaults();
    }
}
