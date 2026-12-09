using Godswar.Server.Application.Rates;
using Godswar.Server.Application.World;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Game;
using Godswar.Server.Infrastructure.WorldContent;

namespace Godswar.Server.ProtocolChecks;

// MONSTER-CURVES (the admin 25 Nov, monster workbench build step 1): hot per-map stat curves. Neutral fixture names only.
internal static class MonsterCurveChecks
{
    public const string CheckName =
        "MONSTER-CURVES hot stat curves: empty = unchanged everywhere, explicit GM / step values never scaled, groups, instance hooks, reload validation";

    private const short Field = 31;           // a neutral spawn-row map
    private const string Normal = "A_normal_testmob_001";
    private const string Elite = "A_elite_testmob_002";
    private const string Boss = "A_boss_testmob_003";
    private const string Pet = "A_normal_testpet_004";

    public static Task RunAsync()
    {
        try
        {
            MonsterCurves.InstallRanks(
            [
                Template(Normal, elite: false, boss: false, pet: false),
                Template(Elite, elite: true, boss: false, pet: false),
                Template(Boss, elite: false, boss: true, pet: false),
                Template(Pet, elite: false, boss: false, pet: true)
            ]);
            CheckCurveMaths();
            CheckEmptyIsIdentity();
            CheckSpawnMapProfiles();
            CheckSpawnHealth();
            CheckInstanceHooks();
            CheckLoaderValidation();
        }
        finally
        {
            MonsterCurves.Install(MonsterCurveSet.Empty);
            MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Empty);
            ServerRates.ResetToDefaults();
        }
        return Task.CompletedTask;
    }

    private static GameplayMonsterTemplateDefinition Template(string key, bool elite, bool boss, bool pet) =>
        new("check", "check", Field, "Check_All", key, key, boss ? "boss" : elite ? "elite" : "normal", boss, elite, pet, 1, null);

    private static CapturedMonsterSpawn Spawn(string key, uint objectId, uint level, uint hp = 10_000, short map = Field) =>
        Program.CreateCapturedMonster(objectId, 0f, 0f, key, tier: level, maximumHealth: hp, mapId: map, sceneKey: "Check_All");

    private static MonsterCurveSet Set(params (short Map, string Group, string Stat, string Points)[] rows) =>
        MonsterCurveRuntime.Build(rows);

    private static void CheckCurveMaths()
    {
        var c = MonsterCurve.Parse([(140, 100m), (200, 300m)]);
        Check.Equal(100m, c.At(1), "flat below the first point");
        Check.Equal(100m, c.At(140), "first point");
        Check.Equal(200m, c.At(170), "linear between points");
        Check.Equal(300m, c.At(200), "last point");
        Check.Equal(300m, c.At(9_999), "flat above the last point");
        Check.Equal(150m, MonsterCurve.Parse([(50, 150m)]).At(180), "a one-point curve is flat");
        Check.Equal(5_000, MonsterCurves.Scale(2_500, 200m), "int scale");
        Check.Equal(1u, MonsterCurves.Scale(1u, 10m), "a value above 0 never drops below 1");
        Check.Equal(0u, MonsterCurves.Scale(0u, 300m), "0 stays 0 (a miss stays a miss)");
        Check.Equal(uint.MaxValue, MonsterCurves.Scale(uint.MaxValue - 3, 500m), "HP clamps to its packet field");
    }

    private static void CheckEmptyIsIdentity()
    {
        MonsterCurves.Install(MonsterCurveSet.Empty);
        MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Empty);
        foreach (var key in new[] { Normal, Elite, Boss, Pet })
        {
            for (uint level = 1; level <= 200; level += 7)
            {
                var spawn = Spawn(key, 50_000 + level, level);
                var before = MonsterCombatProfileCatalog.ApplyCurve(spawn,
                    MonsterCombatProfileCatalog.Empty.Resolve(spawn), MonsterAttributeOverride.None, false, false);
                Check.Equal(MonsterCombatProfileCatalog.Empty.Resolve(spawn), before, $"empty curves: profile of {key} Lv{level} unchanged");
                Check.Equal(10_000u, MonsterCurveHealth.Maximum(spawn), $"empty curves: HP of {key} Lv{level} unchanged");
                Check.Equal(10_000u, MonsterCurveHealth.Current(spawn), "empty curves: current HP unchanged");
            }
        }
        // A curve at 100 everywhere is the same as none.
        MonsterCurves.Install(Set((Field, "all", "hp", "[[1,100]]"), (Field, "all", "attack", "[[1,100],[200,100]]"),
            (Field, "all", "defence", "[[1,100]]"), (Field, "all", "ratings", "[[1,100]]")));
        var lv150 = Spawn(Normal, 50_150, 150);
        MonsterCurves.Install(MonsterCurveSet.Empty);
        var stock = MonsterCombatProfileCatalog.Empty.Resolve(lv150);
        MonsterCurves.Install(Set((Field, "all", "hp", "[[1,100]]"), (Field, "all", "attack", "[[1,100],[200,100]]")));
        Check.Equal(stock, MonsterCombatProfileCatalog.Empty.Resolve(lv150), "curves at 100 = stock profile");
        Check.Equal(10_000u, MonsterCurveHealth.Maximum(lv150), "curves at 100 = stock HP");
        Check.Equal(1_000u, MonsterCurves.ScaleHitDamage(205, "boss", 150, 1_000), "no 205 curve: hit unchanged");
        MonsterCurves.Install(MonsterCurveSet.Empty);
        var party = new[] { (1, 150), (2, 120) };
        foreach (var rank in new[] { AtlantisMonsterRank.Normal, AtlantisMonsterRank.Elite, AtlantisMonsterRank.Boss })
        {
            var s = AtlantisSpawnBalancePolicy.Resolve(party, 2, rank);
            Check.Equal(s, AtlantisRankScale.ScaleHp(s, rank), $"empty curves: Atlantis {rank} HP = the stock balance");
        }
        for (var island = 1; island <= 8; island++)
        {
            Check.Equal(8_000_000u, WonderlandIslandScale.CurveHp(island, 200, 8_000_000), $"empty curves: Wonderland island {island} HP");
            Check.Equal(4_321u, WonderlandIslandScale.CurveDamage(island, 200, 4_321), $"empty curves: Wonderland island {island} hit");
        }
    }

    private static void CheckSpawnMapProfiles()
    {
        MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Empty);
        MonsterCurves.Install(MonsterCurveSet.Empty);
        var spawn = Spawn(Normal, 50_300, 150);
        var stock = MonsterCombatProfileCatalog.Empty.Resolve(spawn);
        MonsterCurves.Install(Set((Field, "all", "attack", "[[1,200]]"), (Field, "all", "defence", "[[1,50]]"),
            (Field, "all", "ratings", "[[100,100],[200,300]]")));
        var curved = MonsterCombatProfileCatalog.Empty.Resolve(spawn);
        Check.Equal(stock.PhysicalAttack * 2, curved.PhysicalAttack, "attack curve 200% doubles the formula attack");
        Check.Equal(stock.MagicAttack * 2, curved.MagicAttack, "... both attack kinds");
        Check.Equal(MonsterCurves.Scale(stock.PhysicalDefense, 50m), curved.PhysicalDefense, "defence curve 50%");
        Check.Equal(MonsterCurves.Scale(stock.Hit, 200m), curved.Hit, "ratings curve at Lv150 = 200% (linear 100->300 over 100-200)");
        Check.Equal(stock.Level, curved.Level, "the curve never changes level");

        // Explicit GM values (a step row included) are the last word: never scaled.
        var stepRow = new MonsterAttributeOverride(PhysicalAttack: 2_961, MagicAttack: 2_961, AttackStep: MonsterAttributeOverride.W23NewMapsStep,
            OffPhysicalAttack: 800, OffMagicAttack: 900);
        MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Create([], [], [((Field, Normal), stepRow)]));
        var withStep = MonsterCombatProfileCatalog.Empty.Resolve(spawn);
        Check.Equal(2_961, withStep.PhysicalAttack, "a W23 step attack is never scaled by the curve");
        Check.Equal(MonsterCurves.Scale(stock.PhysicalDefense, 50m), withStep.PhysicalDefense, "... while the formula defence still is");
        ServerRates.Install(ServerRatesSnapshot.Create([KeyValuePair.Create(MonsterAttackSwitches.W23NewMaps, 0m)],
            1, DateTimeOffset.UtcNow, "check", "test"));
        Check.Equal(800, MonsterCombatProfileCatalog.Empty.Resolve(spawn).PhysicalAttack,
            "switch off: the pre-step attack (an explicit backup value) comes back, unscaled");
        MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Create([], [],
            [((Field, Normal), stepRow with { OffPhysicalAttack = null, OffMagicAttack = null })]));
        Check.Equal(stock.PhysicalAttack * 2, MonsterCombatProfileCatalog.Empty.Resolve(spawn).PhysicalAttack,
            "switch off on a row the step created: the formula attack comes back, and the curve scales it");
        ServerRates.ResetToDefaults();

        var edit = new MonsterSpawnEdit(true, null, null, null, new MonsterAttributeOverride(Hit: 777));
        MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Create([], [((Field, 50_300u), edit)], []));
        var withEdit = MonsterCombatProfileCatalog.Empty.Resolve(spawn);
        Check.Equal(777, withEdit.Hit, "a per-spawn hand value is never scaled");
        Check.Equal(MonsterCurves.Scale(stock.Dodge, 200m), withEdit.Dodge, "... the other ratings still are");
        MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Empty);

        // Groups: a rank curve replaces the map's "all" curve for that rank.
        MonsterCurves.Install(Set((Field, "all", "attack", "[[1,200]]"), (Field, "boss", "attack", "[[1,300]]")));
        var bossSpawn = Spawn(Boss, 50_301, 150);
        MonsterCurves.Install(MonsterCurveSet.Empty);
        var bossStock = MonsterCombatProfileCatalog.Empty.Resolve(bossSpawn);
        MonsterCurves.Install(Set((Field, "all", "attack", "[[1,200]]"), (Field, "boss", "attack", "[[1,300]]")));
        Check.Equal(MonsterCurves.Scale(bossStock.PhysicalAttack, 300m), MonsterCombatProfileCatalog.Empty.Resolve(bossSpawn).PhysicalAttack,
            "the boss curve wins for a boss");
        Check.Equal(stock.PhysicalAttack * 2, MonsterCombatProfileCatalog.Empty.Resolve(spawn).PhysicalAttack, "a normal uses 'all'");
        Check.Equal(MonsterCombatProfileCatalog.Empty.Resolve(Spawn(Normal, 50_302, 150, map: 32)).PhysicalAttack, stock.PhysicalAttack,
            "a curve is per map: another map keeps the formula");
        MonsterCurves.Install(MonsterCurveSet.Empty);
        var petStock = MonsterCombatProfileCatalog.Empty.Resolve(Spawn(Pet, 50_303, 150));
        MonsterCurves.Install(Set((Field, "all", "attack", "[[1,200]]")));
        Check.Equal(petStock, MonsterCombatProfileCatalog.Empty.Resolve(Spawn(Pet, 50_303, 150)), "pets are never curved");
        MonsterCurves.Install(Set((205, "all", "attack", "[[1,200]]"), (205, "all", "defence", "[[1,200]]")));
        var atlantis = Spawn(Normal, 50_304, 150, map: 205);
        MonsterCurves.Install(MonsterCurveSet.Empty);
        var atlantisStock = MonsterCombatProfileCatalog.Empty.Resolve(atlantis);
        MonsterCurves.Install(Set((205, "all", "attack", "[[1,200]]"), (205, "all", "defence", "[[1,200]]")));
        Check.Equal(atlantisStock, MonsterCombatProfileCatalog.Empty.Resolve(atlantis),
            "code-built maps are not curved in the profile (their attack is curved at the hit)");
        MonsterCurves.Install(MonsterCurveSet.Empty);
    }

    private static void CheckSpawnHealth()
    {
        MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Empty);
        MonsterCurves.Install(Set((Field, "all", "hp", "[[100,100],[200,300]]"), (Field, "elite", "hp", "[[1,50]]")));
        Check.Equal(20_000u, MonsterCurveHealth.Maximum(Spawn(Normal, 50_400, 150)), "HP curve at Lv150 = 200%");
        Check.Equal(5_000u, MonsterCurveHealth.Maximum(Spawn(Elite, 50_401, 150)), "the elite HP curve");
        Check.Equal(10_000u, MonsterCurveHealth.Maximum(Spawn(Pet, 50_402, 150)), "pets keep their HP (capturable 10-HP rule)");
        Check.Equal(10_000u, MonsterCurveHealth.Maximum(Spawn(Normal, 50_403, 150, map: 204)), "Medusa HP stays the rule's");
        Check.Equal(10_000u, MonsterCurveHealth.Maximum(Spawn(Normal, 50_404, 150, map: 207)), "Wonderland is curved in its own plan");
        var edit = new MonsterSpawnEdit(true, null, null, null, new MonsterAttributeOverride(MaximumHealth: 10_000));
        MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Create([], [((Field, 50_405u), edit)], []));
        Check.Equal(10_000u, MonsterCurveHealth.Maximum(Spawn(Normal, 50_405, 150)), "an explicit HP edit is never scaled");
        MonsterOverrideCatalog.Install(MonsterOverrideSnapshot.Empty);
        var hurt = Program.CreateCapturedMonster(50_406, 0f, 0f, Normal, tier: 150, maximumHealth: 10_000, mapId: Field, sceneKey: "Check_All");
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hurt.Packet.AsSpan(20, 4), 2_500);
        Check.Equal(5_000u, MonsterCurveHealth.Current(hurt), "a packet below full keeps its fraction");
        MonsterCurves.Install(MonsterCurveSet.Empty);
    }

    private static void CheckInstanceHooks()
    {
        MonsterCurves.Install(MonsterCurveSet.Empty);
        var party = new[] { (1, 150), (2, 150) };
        var boss = AtlantisSpawnBalancePolicy.Resolve(party, 3, AtlantisMonsterRank.Boss);
        var normal = AtlantisSpawnBalancePolicy.Resolve(party, 3, AtlantisMonsterRank.Normal);
        // A flat curve = the W21 slider at the same value (the migration's promise).
        MonsterCurves.Install(Set((205, "boss", "hp", "[[1,150]]"), (205, "boss", "attack", "[[1,150]]")));
        Check.Equal(AtlantisRankScale.ScaleHp(boss, 150m).MaximumHealth, AtlantisRankScale.ScaleHp(boss, AtlantisMonsterRank.Boss).MaximumHealth,
            "Atlantis: a flat 150 boss HP curve = the 150% slider");
        Check.Equal(normal, AtlantisRankScale.ScaleHp(normal, AtlantisMonsterRank.Normal), "Atlantis: other ranks untouched");
        Check.Equal(AtlantisRankScale.Scale(1_000, 150m), AtlantisRankScale.CurveDamage(205, 42_010, "B_bossG_octopus_001", 150, 1_000),
            "Atlantis: a flat 150 boss attack curve = the 150% damage slider");
        Check.Equal(1_000u, AtlantisRankScale.CurveDamage(205, 42_011, "B_normalG_fish_001", 150, 1_000), "Atlantis: normal hits untouched");
        foreach (var (objectId, placement) in AtlantisPetSpawnPolicy.Spawns)
            Check.Equal(1_000u, AtlantisRankScale.CurveDamage(205, objectId, placement.TemplateKey, 150, 1_000), "Atlantis pets never curved");
        MonsterCurves.Install(Set((207, "island3", "hp", "[[1,150]]"), (207, "island3", "attack", "[[100,100],[200,200]]")));
        Check.Equal(WonderlandIslandScale.ScaleHp(3, 8_000_000) * 3 / 2, WonderlandIslandScale.CurveHp(3, 200, 8_000_000),
            "Wonderland: a flat 150 island HP curve = 150%");
        Check.Equal(8_000_000u, WonderlandIslandScale.CurveHp(4, 200, 8_000_000), "Wonderland: another island untouched");
        Check.Equal(3_000u, WonderlandIslandScale.CurveDamage(3, 150, 2_000), "Wonderland: island attack curve at Lv150 = 150%");
        MonsterCurves.Install(Set((204, "all", "attack", "[[1,200]]")));
        Check.Equal(2_000u, MonsterCurves.ScaleHitDamage(204, "normal", 120, 1_000), "Medusa: the attack curve scales its hits");
        Check.Equal(1_000u, MonsterCurves.ScaleHitDamage(Field, "normal", 120, 1_000), "spawn maps are not curved at the hit (profile only)");
        MonsterCurves.Install(MonsterCurveSet.Empty);
    }

    private static void CheckLoaderValidation()
    {
        void Refused(string what, params (short, string, string, string)[] rows)
        {
            try
            {
                MonsterCurveRuntime.Build(rows);
                Check.True(false, $"refused: {what}");
            }
            catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException or FormatException or InvalidOperationException)
            {
            }
        }
        Refused("percent above 500", (Field, "all", "hp", "[[1,600]]"));
        Refused("percent below 10", (Field, "all", "hp", "[[1,5]]"));
        Refused("level 0", (Field, "all", "hp", "[[0,100]]"));
        Refused("level twice", (Field, "all", "hp", "[[10,100],[10,120]]"));
        Refused("unknown stat", (Field, "all", "speed", "[[1,100]]"));
        Refused("unknown group", (Field, "island9", "hp", "[[1,100]]"));
        Refused("not an array", (Field, "all", "hp", "{\"a\":1}"));
        Refused("17 points", (Field, "all", "hp", "[" + string.Join(",", Enumerable.Range(1, 17).Select(static i => $"[{i},100]")) + "]"));
        var set = MonsterCurveRuntime.Build([(Field, "all", "hp", "[[200,300],[100,100]]")]);
        Check.Equal(200m, set.Percent(Field, null, MonsterCurves.Hp, 150), "points are sorted by level");
        Check.Equal(12, set.Revision.Length, "a revision hash for the editor");
        Check.Equal("empty", MonsterCurveRuntime.Build([]).Revision, "no rows = the empty revision");
    }
}
