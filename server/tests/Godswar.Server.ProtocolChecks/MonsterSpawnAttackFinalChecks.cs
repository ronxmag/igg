using Godswar.Server.Application.Rates;
using Godswar.Server.Application.World;
using Godswar.Server.Game;

namespace Godswar.Server.ProtocolChecks;

// MR3: a per-spawn attack (GM spawn edit, MR3's Parnitha Port rows) is final: the W25 "suggested" low-level attack never
// raises it; a spawn of the same template without its own attack still takes the suggestion.
internal static class MonsterSpawnAttackFinalChecks
{
    public const string CheckName = "MR3: a per-spawn attack is final; the suggested low-level attack does not override it";

    public static Task RunAsync()
    {
        try
        {
            const short map = 12;
            const string key = "B_normalB_godsguard_010";
            MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Create([],
                [((map, 9001u), new MonsterSpawnEdit(true, null, null, null, new MonsterAttributeOverride(PhysicalAttack: 1002, MagicAttack: 1002)))],
                [((map, key), new MonsterAttributeOverride(PhysicalAttack: 1075, MagicAttack: 1075, SuggestedPhysicalAttack: 1453))]));
            ServerRates.Install(ServerRatesSnapshot.Create([KeyValuePair.Create(MonsterAttackSwitches.SuggestedLowLevel, 1m)], 1,
                DateTimeOffset.UtcNow, "check", "test"));
            var own = MonsterCombatProfileCatalog.Empty.Resolve(Program.CreateCapturedMonster(9001, 0f, 0f, key, tier: 85, maximumHealth: 7000, mapId: map, sceneKey: "Parnitha_2"));
            var other = MonsterCombatProfileCatalog.Empty.Resolve(Program.CreateCapturedMonster(9002, 0f, 0f, key, tier: 85, maximumHealth: 7000, mapId: map, sceneKey: "Parnitha_2"));
            Check.Equal(1002, own.PhysicalAttack, "per-spawn attack kept with the suggestion on");
            Check.Equal(1453, other.PhysicalAttack, "a spawn without its own attack takes the suggestion");
        }
        finally
        {
            ServerRates.ResetToDefaults();
            MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Empty);
        }
        return Task.CompletedTask;
    }
}
