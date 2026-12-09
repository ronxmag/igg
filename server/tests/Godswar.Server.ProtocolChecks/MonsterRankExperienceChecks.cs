using Godswar.Server.Application.Rates;
using Godswar.Server.Application.Rewards;
using Godswar.Server.Application.World;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Game;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// MR1: the 2008 rank step on kill EXP (normal 1, elite 5, boss 20/30/40 by level band <100/<140/140+), behind a hot switch that
// defaults on; off = every monster pays a normal's EXP (the stock reward before MR1). Talent EXP never changes.
internal static class MonsterRankExperienceChecks
{
    public const string CheckName = "MR1: elites x5 and bosses x20/30/40 by level kill EXP (2008), hot switch, talent EXP unchanged";
    private const short Field = 31;

    public static Task RunAsync()
    {
        try
        {
            MonsterCurves.InstallRanks(
            [
                Template("A_normal_testmob_001", false, false, false), Template("A_elite_testmob_002", true, false, false),
                Template("A_boss_testmob_003", false, true, false), Template("B_boss_testmob_004", false, true, false),
                Template("C_boss_testmob_005", false, true, false), Template("c_elite_testmob_006", true, false, false),
                Template("A_boss_testpet_007", false, true, true)
            ]);
            var def = ServerRateCatalog.Get(MonsterRankExperience.SwitchKey);
            Check.Equal(1m, def.DefaultValue, "the switch defaults on (the admin mr1 o1)");
            Check.Equal((0m, 1m), (def.MinimumValue, def.MaximumValue), "the switch is 0 or 1");

            ServerRates.ResetToDefaults();
            var basis = MonsterRewardCatalog.Resolve(150, 140, MonsterRewardPolicySnapshot.Default);
            // the 2008 bosses at their own levels give exactly their 2008 Exp (A_ 20 at Lv47-93, B_ 30 at Lv120, C_ 40 at Lv149-200)
            foreach (var (level, want) in new[] { (47, 20), (93, 20), (99, 20), (100, 30), (120, 30), (139, 30), (140, 40), (149, 40), (200, 40) })
                Check.Equal(want, MonsterRankExperience.BossBand(level), "boss band at Lv" + level);
            foreach (var (key, want) in new[] { ("A_normal_testmob_001", 1), ("A_elite_testmob_002", 5), ("A_boss_testmob_003", 40),
                         ("B_boss_testmob_004", 40), ("C_boss_testmob_005", 40), ("c_elite_testmob_006", 5), ("A_boss_testpet_007", 1),
                         ("Z_unknown_template", 1) })
            {
                Check.Equal(want, MonsterRankExperience.Current(Field, key, 150), "multiplier at Lv150 " + key);
                var reward = MonsterRewardCatalog.Resolve(Monster(key, 150), 140, MonsterRewardPolicySnapshot.Default);
                Check.Equal(basis.Experience * want, reward.Experience, "kill EXP x" + want + " for " + key);
                Check.Equal(basis.TalentExperience, reward.TalentExperience, "talent EXP unchanged for " + key);
                Check.Equal(basis.Experience * want, MonsterRewardCatalog.ResolveStockReward(Monster(key, 150)).Experience,
                    "party stock reward x" + want + " for " + key);
                Check.Equal(MonsterRewardCatalog.ResolvePetExperience(150, 140, MonsterRewardPolicySnapshot.Default),
                    MonsterRewardCatalog.ResolvePetExperience(Monster(key, 150), 140, MonsterRewardPolicySnapshot.Default),
                    "pet EXP unchanged for " + key);
            }
            Check.Equal(0, MonsterRewardCatalog.Resolve(Monster("C_boss_testmob_005", 150), PlayerExperienceCatalog.MaximumLevel,
                MonsterRewardPolicySnapshot.Default).Experience, "nothing at the level cap");
            Check.Equal(int.MaxValue, MonsterRankExperience.Apply(int.MaxValue / 2, 40), "no overflow");

            ServerRates.Install(ServerRatesSnapshot.Create([KeyValuePair.Create(MonsterRankExperience.SwitchKey, 0m)], 1,
                DateTimeOffset.UtcNow, "check", "test"));
            Check.Equal(basis.Experience, MonsterRewardCatalog.Resolve(Monster("C_boss_testmob_005", 150), 140,
                MonsterRewardPolicySnapshot.Default).Experience, "switch off: a boss pays a normal's EXP (before MR1)");
            Check.Equal(1, MonsterRankExperience.Current(Field, "A_elite_testmob_002", 150), "switch off: x1");
        }
        finally
        {
            ServerRates.ResetToDefaults();
            MonsterCurves.InstallRanks([]);
        }
        return Task.CompletedTask;
    }

    private static GameplayMonsterTemplateDefinition Template(string key, bool elite, bool boss, bool pet) =>
        new("check", "check", Field, "Check_All", key, key, boss ? "boss" : elite ? "elite" : "normal", boss, elite, pet, 1, null);

    private static MonsterRuntimeSnapshot Monster(string key, uint level) =>
        new(Program.CreateCapturedMonster(9001, 0f, 0f, key, tier: level, maximumHealth: 1000, mapId: Field, sceneKey: "Check_All"),
            0, 0, 0, 0, 0, 0, 0, 1000, false, true, false, 0, 0, 0, 0, 0, DateTimeOffset.UtcNow, null, null,
            MonsterCombatPhase.None, null, 1, 1, Guid.NewGuid());
}
