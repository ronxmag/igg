using Godswar.Server.Application.Rates;
using Godswar.Server.Game;
using Godswar.Server.World.Systems.Combat;

namespace Godswar.Server.ProtocolChecks;

// MR5: 2008 magic damage append for the 8 step templates, on by default (the admin mr5b); on = a magic damage bonus after defence on the
// monster's attack (normal maps and Wonderland), physical monsters and uncovered templates never change.
internal static class MonsterMagicAppendChecks
{
    public const string CheckName = "MR5: 2008 magic damage append (8 step templates), on by default, bonus after defence";

    public static Task RunAsync()
    {
        try
        {
            Check.Equal(1m, ServerRateCatalog.Get(MonsterMagicAppend.SwitchKey).DefaultValue, "ships on");
            Check.Equal(8, MonsterMagicAppend.Covered.Count, "8 templates covered");
            Check.Equal(10_000, MonsterMagicAppend.BasisPoints(18, "A_boss_mage_018"), "Barryonyx +100%");
            Check.Equal(500, MonsterMagicAppend.BasisPoints(17, "B_elite_dragon_001"), "Young RedDragon +5%");
            var magic = new MonsterCombatProfile(MonsterAttackDamageKind.Magical, 2f, 92, 1427, 1427, 100, 100, 100, 100, 10, 10, false, true);
            var spawn = Program.CreateCapturedMonster(9001, 0f, 0f, "A_boss_mage_018", tier: 92, maximumHealth: 1000, mapId: 18, sceneKey: "Megara_All");
            ServerRates.ResetToDefaults();
            Check.Equal(10_000, MonsterMagicAppend.Apply(spawn, magic).MagicDamageAppendBasisPoints, "default (on): +100%");
            ServerRates.Install(ServerRatesSnapshot.Create([KeyValuePair.Create(MonsterMagicAppend.SwitchKey, 0m)], 1, DateTimeOffset.UtcNow, "check", "test"));
            Check.Equal(magic, MonsterMagicAppend.Apply(spawn, magic), "off: unchanged");
            ServerRates.Install(ServerRatesSnapshot.Create([KeyValuePair.Create(MonsterMagicAppend.SwitchKey, 1m)], 1, DateTimeOffset.UtcNow, "check", "test"));
            var on = MonsterMagicAppend.Apply(spawn, magic);
            Check.Equal(10_000, on.MagicDamageAppendBasisPoints, "on: +100% on the profile");
            Check.Equal(10_000, on.ToAttackerStats().MagicDamageBonusBasisPoints, "carried to the attacker (Wonderland path)");
            var phys = magic with { AttackKind = MonsterAttackDamageKind.Physical };
            Check.Equal(phys, MonsterMagicAppend.Apply(spawn, phys), "physical attacks never change");
            var other = Program.CreateCapturedMonster(9002, 0f, 0f, "A_boss_mage_018", tier: 92, maximumHealth: 1000, mapId: 3, sceneKey: "Parnitha_1");
            Check.Equal(magic, MonsterMagicAppend.Apply(other, magic), "same template on another map: not covered");
            // the bonus is applied after defence: twice the post-defence damage (before absorb)
            var target = new CombatTargetStats { Level = 92, MagicDefense = 427 };
            var baseHit = AuthoredCombatPveCurrent.ResolveBasicAttackForOutcome(magic.ToAttackerStats(), target, CombatHitOutcome.Normal);
            var bonusHit = AuthoredCombatPveCurrent.ResolveBasicAttackForOutcome(on.ToAttackerStats(), target, CombatHitOutcome.Normal);
            Check.Equal(baseHit.Damage * 2, bonusHit.Damage, "magic hit doubles after defence");
        }
        finally
        {
            ServerRates.ResetToDefaults();
        }
        return Task.CompletedTask;
    }
}
