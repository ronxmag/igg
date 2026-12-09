using Godswar.Server.Application.World;

namespace Godswar.Server.ProtocolChecks;

// E4: per-monster hand-edit percent on the code-built maps: after the map curve; HP and attack; empty = unchanged; bounds.
internal static class MonsterTemplatePercentChecks
{
    public const string CheckName = "E4: hand-edit percent per monster on Atlantis/Wonderland/Medusa, after the curve";

    public static Task RunAsync()
    {
        try
        {
            MonsterTemplatePercent.Install(new Dictionary<(short, string, string), decimal>());
            Check.Equal(1000u, MonsterTemplatePercent.ScaleHp(205, "B_bossG_test_001", 1000), "empty = unchanged");
            Check.Equal(500u, MonsterCurves.ScaleHitDamage(205, "boss", 150, 500, "B_bossG_test_001"), "empty: hit unchanged");
            MonsterTemplatePercent.Install(new Dictionary<(short, string, string), decimal>
            {
                [(205, "B_bossG_test_001", "hp")] = 150m,
                [(205, "B_bossG_test_001", "attack")] = 50m,
                [(207, "W_boss_test_002", "attack")] = 200m
            });
            Check.Equal(1500u, MonsterTemplatePercent.ScaleHp(205, "B_bossG_test_001", 1000), "HP x150%");
            Check.Equal(250u, MonsterCurves.ScaleHitDamage(205, "boss", 150, 500, "B_bossG_test_001"), "attack x50% on the hit");
            Check.Equal(500u, MonsterCurves.ScaleHitDamage(205, "boss", 150, 500, "B_normalG_other_001"), "other templates unchanged");
            Check.Equal(500u, MonsterCurves.ScaleHitDamage(31, "boss", 150, 500, "B_bossG_test_001"), "spawn maps unchanged");
            Check.Equal(1000u, MonsterTemplatePercent.ScaleAttack(207, "W_boss_test_002", 500), "Wonderland x200%");
            Check.Equal(1u, MonsterTemplatePercent.ScaleHp(205, "B_bossG_test_001", 0) + 1u, "0 stays 0");
            var refused = false;
            try { MonsterTemplatePercent.Install(new Dictionary<(short, string, string), decimal> { [(205, "x", "hp")] = 600m }); }
            catch (InvalidDataException) { refused = true; }
            Check.True(refused, "a percent above 500 is refused");
            Check.Equal(1500u, MonsterTemplatePercent.ScaleHp(205, "B_bossG_test_001", 1000), "a refused set keeps the last good one");
        }
        finally
        {
            MonsterTemplatePercent.Install(new Dictionary<(short, string, string), decimal>());
        }
        return Task.CompletedTask;
    }
}
