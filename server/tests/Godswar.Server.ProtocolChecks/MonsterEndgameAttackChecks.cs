using Godswar.Server.Application.Rates;
using Godswar.Server.Application.World;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Game;

namespace Godswar.Server.ProtocolChecks;

// MR2: the end-game attack step. On by default (the admin mr2b); off = exactly the attack before; on = Delphi Forest (map 20)
// and world bosses hit harder by the percent setting (default 300), last at the hit; other maps, passive templates and pets never change.
internal static class MonsterEndgameAttackChecks
{
    public const string CheckName = "MR2: end-game attack step (Delphi Forest + world bosses), on by default at 300%, percent hot";

    public static Task RunAsync()
    {
        try
        {
            MonsterCurves.InstallRanks(
            [
                Template(20, "A_normal_delphimob_001", false), Template(31, "A_normal_fieldmob_001", false),
                Template(31, "C_boss_fieldboss_001", false), Template(20, "A_normal_delphipet_001", true)
            ]);
            MonsterEndgameAttack.InstallWorldBosses([(31, "C_boss_fieldboss_001")]);
            var off = ServerRateCatalog.Get(MonsterEndgameAttack.SwitchKey);
            Check.Equal(1m, off.DefaultValue, "the switch ships on");
            Check.Equal(300m, ServerRateCatalog.Get(MonsterEndgameAttack.PercentKey).DefaultValue, "default percent 300");
            var p = new MonsterCombatProfile(MonsterAttackDamageKind.Physical, 2f, 150, 3000, 2000, 1000, 1000, 1000, 1000, 100, 100, false, false);

            ServerRates.ResetToDefaults();
            Check.Equal(9000, MonsterEndgameAttack.Apply(Spawn(20, "A_normal_delphimob_001"), p).PhysicalAttack, "default (on, 300%): Delphi x3");
            Set(0m, 300m);
            Check.Equal(p, MonsterEndgameAttack.Apply(Spawn(20, "A_normal_delphimob_001"), p), "off: Delphi unchanged");
            Check.Equal(p, MonsterEndgameAttack.Apply(Spawn(31, "C_boss_fieldboss_001"), p), "off: world boss unchanged");

            Set(1m, 200m);
            var d = MonsterEndgameAttack.Apply(Spawn(20, "A_normal_delphimob_001"), p);
            Check.Equal((6000, 4000), (d.PhysicalAttack, d.MagicAttack), "on: Delphi attack x2");
            Check.Equal((p.PhysicalDefense, p.Hit, p.CriticalResistance), (d.PhysicalDefense, d.Hit, d.CriticalResistance), "only attack changes");
            Check.Equal(6000, MonsterEndgameAttack.Apply(Spawn(31, "C_boss_fieldboss_001"), p).PhysicalAttack, "on: world boss x2");
            Check.Equal(p, MonsterEndgameAttack.Apply(Spawn(31, "A_normal_fieldmob_001"), p), "on: other maps unchanged");
            Check.Equal(p, MonsterEndgameAttack.Apply(Spawn(20, "A_normal_delphipet_001"), p), "on: pets unchanged");
            Check.Equal(p, MonsterEndgameAttack.Apply(Spawn(20, "A_normals_greecewarrior_001"), p), "on: passive templates unchanged");
            Set(1m, 150m);
            Check.Equal(4500, MonsterEndgameAttack.Apply(Spawn(20, "A_normal_delphimob_001"), p).PhysicalAttack, "percent is hot (150)");
            Set(1m, 9999m);
            Check.Equal(15000, MonsterEndgameAttack.Apply(Spawn(20, "A_normal_delphimob_001"), p).PhysicalAttack, "percent capped at 500");
            Set(0m, 300m);
            Check.Equal(p, MonsterEndgameAttack.Apply(Spawn(20, "A_normal_delphimob_001"), p), "switch off ignores the percent");
        }
        finally
        {
            ServerRates.ResetToDefaults();
            MonsterEndgameAttack.InstallWorldBosses([]);
            MonsterCurves.InstallRanks([]);
        }
        return Task.CompletedTask;
    }

    private static void Set(decimal on, decimal percent) => ServerRates.Install(ServerRatesSnapshot.Create(
        [KeyValuePair.Create(MonsterEndgameAttack.SwitchKey, on), KeyValuePair.Create(MonsterEndgameAttack.PercentKey, percent)],
        1, DateTimeOffset.UtcNow, "check", "test"));

    private static GameplayMonsterTemplateDefinition Template(short map, string key, bool pet) =>
        new("check", "check", map, "Check_All", key, key, "normal", false, false, pet, 1, null);

    private static CapturedMonsterSpawn Spawn(short map, string key) =>
        Program.CreateCapturedMonster(9001, 0f, 0f, key, tier: 150, maximumHealth: 1000, mapId: map, sceneKey: "Check_All");
}
