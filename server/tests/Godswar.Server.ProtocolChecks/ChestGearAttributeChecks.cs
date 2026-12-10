using System.Security.Cryptography;
using System.Text;
using Godswar.Server.Application.Rates;
using Godswar.Server.Application.World.Content;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// CHEST-GEAR: Iron Box / Minoan Chest gear rolls 3 or 4 class-suited bonus attributes with the drop roller.
internal static class ChestGearAttributeChecks
{
    public const string CheckName = "CHEST-GEAR Iron Box / Minoan Chest / Pandora Box gear rolls 3-4 class-suited attributes";

    /// <summary>Set to a file path to write the distribution report there.</summary>
    private const string ReportVariable = "GODSWAR_CHESTGEAR_REPORT";

    private const int Rolls = 20_000;

    // The data step's profiles (Development/chest-gear-2026-11-26/sql/10-chest-gear-profiles.sql).
    private static readonly LootRollProfile[] Profiles =
    [
        new("chest_iron_lv001", 0, 0, 0, 7000, 3000, 1, 2, 5000, 2, 3, 5000),
        new("chest_iron_lv050", 0, 0, 0, 7000, 3000, 1, 2, 5000, 3, 4, 5000),
        new("chest_iron_lv080", 0, 0, 0, 7000, 3000, 2, 3, 5000, 3, 5, 5000),
        new("chest_iron_lv100", 0, 0, 0, 7000, 3000, 3, 4, 5000, 5, 6, 5000), // BOXES-TIER: was Q2-3 G4-5
        new("chest_minoan_lv001", 0, 0, 0, 6000, 4000, 1, 2, 5000, 3, 4, 5000),
        new("chest_minoan_lv050", 0, 0, 0, 6000, 4000, 2, 3, 5000, 3, 5, 5000),
        new("chest_minoan_lv080", 0, 0, 0, 6000, 4000, 2, 4, 5000, 4, 5, 5000),
        new("chest_minoan_lv100", 0, 0, 0, 6000, 4000, 3, 4, 5000, 5, 6, 5000),
        new("chest_pandora_lv001", 0, 0, 0, 6000, 4000, 1, 2, 5000, 3, 4, 5000),
        new("chest_pandora_lv050", 0, 0, 0, 6000, 4000, 2, 3, 5000, 3, 5, 5000),
        new("chest_pandora_lv080", 0, 0, 0, 6000, 4000, 2, 4, 5000, 4, 5, 5000),
        new("chest_pandora_lv100", 0, 0, 0, 6000, 4000, 3, 4, 5000, 5, 6, 5000),
        // BOXES-TIER (Development/boxes-2026-11-28/sql/10-box-tiers.sql): the top boxes, Lv140+.
        new("chest_iron_lv140", 0, 0, 0, 7000, 3000, 3, 5, 5000, 5, 7, 5000),
        new("chest_minoan_lv140", 0, 0, 0, 6000, 4000, 3, 5, 5000, 5, 7, 5000),
        new("chest_pandora_lv140", 0, 0, 0, 6000, 4000, 3, 5, 5000, 5, 7, 5000),
    ];

    // Glaive (1004, warrior sword) and Red Star Ring (3209, every class), as item_allowed_attributes lists them on live.
    private static readonly LootAttributeOption[] Glaive =
    [
        new(0, 0), new(40, 4), new(60, 6), new(80, 8), new(110, 11), new(130, 13), new(140, 14), new(150, 15),
        new(160, 16), new(180, 18), new(240, 19), new(200, 0), new(201, 4), new(210, 8), new(211, 6)
    ];

    private static readonly LootAttributeOption[] RedStarRing =
    [
        new(0, 0), new(1, 0), new(20, 2), new(21, 2), new(60, 6), new(80, 8), new(90, 9), new(110, 11),
        new(130, 13), new(131, 13), new(180, 18), new(240, 19), new(250, 20)
    ];

    // Stat type of each id above (the roll returns ids only).
    private static readonly Dictionary<short, short> StatType = Glaive.Concat(RedStarRing)
        .DistinctBy(static o => o.AttributeId).ToDictionary(static o => o.AttributeId, static o => o.StatType);

    public static Task RunAsync()
    {
        try
        {
            ServerRates.ResetToDefaults();
            CheckMappingAndSwitch();
            CheckClassFilter();
            CheckDistribution();
        }
        finally
        {
            ServerRates.ResetToDefaults();
        }
        return Task.CompletedTask;
    }

    private static void CheckMappingAndSwitch()
    {
        for (uint box = 4400; box <= 4414; box++)
        {
            Check.True(ChestGearAttributes.TryGetProfileKey(box, out var key) &&
                Profiles.Any(p => p.ProfileKey == key), $"box {box} names a seeded profile");
            Check.True(GiftPackPolicy.TryGetDefinitionForChecks(box, out var pack) && pack.KeyItemId is 4420 or 4421 or 4422,
                $"box {box} is a keyed gift pack");
        }
        Check.True(!ChestGearAttributes.TryGetProfileKey(4415, out _), "Copper Chest (materials) is not in scope");
        var rate = ServerRateCatalog.Get(ChestGearAttributes.RateKey);
        Check.Equal(1m, rate.DefaultValue, "switch defaults to on (inert without the chest_* profile rows)");
        Check.True(ChestGearAttributes.IsEnabled, "switch on at defaults");
        Check.True(Profiles.All(static p => p.IsValid && p.QualityMaximum <= 6 &&
                p.GradeMaximum <= (p.ProfileKey.EndsWith("_lv140", StringComparison.Ordinal) ? 7 : 6)),
            "profiles valid, quality capped at 6, grade at 6 (7 for the Lv140+ top boxes, BOXES-TIER)");
    }

    private static void CheckClassFilter()
    {
        // Physical classes never get magic stats, Priest and Mage never physical ones, Mage never healing.
        Check.True(!ChestGearAttributes.SuitsClass(0, 2) && !ChestGearAttributes.SuitsClass(1, 9) &&
            !ChestGearAttributes.SuitsClass(0, 18) && ChestGearAttributes.SuitsClass(0, 0), "warrior/champion filter");
        Check.True(!ChestGearAttributes.SuitsClass(2, 0) && ChestGearAttributes.SuitsClass(2, 18) &&
            ChestGearAttributes.SuitsClass(2, 2), "priest filter");
        Check.True(!ChestGearAttributes.SuitsClass(3, 8) && !ChestGearAttributes.SuitsClass(3, 18) &&
            ChestGearAttributes.SuitsClass(3, 9), "mage filter");
        // A filter that leaves too few stat types falls back to the whole pool.
        var seed = new byte[32];
        var all = 0;
        for (var i = 0; i < 500; i++)
        {
            RandomNumberGenerator.Fill(seed);
            Check.True(LootRollContent.TryRollOptions(Profiles[7], Glaive, static t => t == 0, 4, seed,
                ServerRatesSnapshot.Default, out var a), "fallback roll");
            if (Ids(a).Any(id => StatType[id] != 0)) all++;
        }
        Check.True(all == 500, "a too-narrow filter uses the whole pool");
        Check.True(!LootRollContent.TryRollOptions(Profiles[0], [], null, 4, seed, ServerRatesSnapshot.Default, out _),
            "no pool, no roll");
        Check.True(!LootRollContent.TryRollOptions(Profiles[0], Glaive, null, 4, seed.AsSpan(0, 8),
            ServerRatesSnapshot.Default, out _), "short seed refused");
    }

    private static void CheckDistribution()
    {
        var report = new StringBuilder();
        var off = new List<string>();
        var seed = new byte[32];
        foreach (var profile in Profiles)
        foreach (var (name, pool, profession) in new[]
                 {
                     ("Glaive/Warrior", Glaive, 0), ("RedStarRing/Champion", RedStarRing, 1),
                     ("RedStarRing/Priest", RedStarRing, 2), ("RedStarRing/Mage", RedStarRing, 3)
                 })
        {
            var counts = new int[5];
            var quality = new SortedDictionary<int, int>();
            var grade = new SortedDictionary<int, int>();
            var statHits = new SortedDictionary<short, int>();
            for (var i = 0; i < Rolls; i++)
            {
                RandomNumberGenerator.Fill(seed);
                Check.True(LootRollContent.TryRollOptions(profile, pool,
                    t => ChestGearAttributes.SuitsClass(profession, t), ChestGearAttributes.MinimumStatTypes, seed,
                    ServerRatesSnapshot.Default, out var a), "roll");
                var ids = Ids(a).ToArray();
                counts[ids.Length]++;
                quality[a.Quality] = quality.GetValueOrDefault(a.Quality) + 1;
                grade[a.Grade] = grade.GetValueOrDefault(a.Grade) + 1;
                if (ids.Length is < 3 or > 4 || a.Attribute5 is not null ||
                    a.AttributeLevel1 is not null || a.AttributeLevel2 is not null || a.AttributeLevel3 is not null ||
                    a.AttributeLevel4 is not null)
                    throw new InvalidOperationException($"{profile.ProfileKey} {name}: bad slots {string.Join(',', ids)}");
                if (ids.Any(static id => !LootRollContent.IsSlotAttribute(id)) ||
                    ids.Select(id => StatType[id]).Distinct().Count() != ids.Length ||
                    ids.Any(id => !ChestGearAttributes.SuitsClass(profession, StatType[id])) ||
                    a.Quality < profile.QualityMinimum || a.Quality > profile.QualityMaximum ||
                    a.Grade < profile.GradeMinimum || a.Grade > profile.GradeMaximum)
                    throw new InvalidOperationException($"{profile.ProfileKey} {name}: bad roll {string.Join(',', ids)} Q{a.Quality} G{a.Grade}");
                foreach (var id in ids) statHits[StatType[id]] = statHits.GetValueOrDefault(StatType[id]) + 1;
            }
            var w = (double)(profile.AttributeWeight3 + profile.AttributeWeight4);
            var four = 100.0 * counts[4] / Rolls;
            if (Math.Abs(four - 100.0 * profile.AttributeWeight4 / w) >= 2.0)
                off.Add($"{profile.ProfileKey} {name}: 4-attribute share {four:F2}% not near the weight");
            report.AppendLine($"{profile.ProfileKey,-19} {name,-22} attrs 3/4 = {100.0 * counts[3] / Rolls:F2}% / {four:F2}%; " +
                $"quality {string.Join(' ', quality.Select(p => $"Q{p.Key}:{100.0 * p.Value / Rolls:F1}%"))}; " +
                $"grade {string.Join(' ', grade.Select(p => $"G{p.Key}:{100.0 * p.Value / Rolls:F1}%"))}; " +
                $"stat types {string.Join(' ', statHits.Select(p => $"{p.Key}:{p.Value}"))}");
        }
        var path = Environment.GetEnvironmentVariable(ReportVariable);
        if (!string.IsNullOrWhiteSpace(path)) File.WriteAllText(path, report.ToString());
        Check.True(off.Count == 0, "attribute-count shares near the weights: " + string.Join("; ", off));
    }

    private static IEnumerable<short> Ids(ItemGrantAttributes a) =>
        new[] { a.Attribute1, a.Attribute2, a.Attribute3, a.Attribute4, a.Attribute5 }
            .Where(static x => x.HasValue).Select(static x => x!.Value);
}
