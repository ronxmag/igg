using System.Text;
using Godswar.Server.Application.Rates;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// BOXES-TIER (the admin la3b o1): the tier contents of the 15 Iron / Minoan / Pandora boxes.
internal static class BoxTierChecks
{
    public const string CheckName = "BOXES-TIER Iron / Minoan / Pandora boxes give tier contents (shares, keys, stacks, Laurels)";

    /// <summary>Set to a file path to write the exact per-class share table there.</summary>
    private const string ReportVariable = "GODSWAR_BOXTIER_REPORT";

    // Items the seeds know (the server's item seeds and the client catalogue) plus the ones only the database's
    // item_templates hold. Every box item was granted by the rig opens of 28-30 Nov (godswar_boxes = W54 live data).
    // The non-gear ids of the tier tables; all 59 are rows of item_templates on the rig copy of live (checked 30 Nov).
    private static readonly uint[] DatabaseOnlyItems = [4001, 4031, 4003, 4033, 4010, 4040, 4180, 4181, 4182, 4200, 4201, 4202, 4210, 4211, 4212, 4213, 4214, 4215, 4216, 4220, 4221, 4222, 4223, 4224, 4225, 4226, 4232, 4233, 4234, 4235, 4259, 4500, 4506, 4900, 9020, 9021, 9022, 9023, 9040, 9041, 9900, 9901, 9902, 9903, 9904, 9905, 9906, 9907, 9908, 9910, 9911, 9912, 9913, 9914, 9915, 10130, 10131, 10132, 10133];

    private static readonly HashSet<uint> Known =
    [
        .. ItemTemplateSeeds.All.Select(static s => (uint)s.Id), .. ClientCatalogItemSeeds.All.Select(static s => (uint)s.Id),
        .. DatabaseOnlyItems
    ];

    private static readonly int[] GearShare = [45_000, 45_000, 45_000, 40_000, 35_000];

    public static Task RunAsync()
    {
        try
        {
            ServerRates.ResetToDefaults();
            var report = new StringBuilder();
            Check.Equal(1m, ServerRateCatalog.Get(GiftPackPolicy.BoxTierRateKey).DefaultValue, "box.tier_contents defaults to on");
            Check.True(GiftPackPolicy.BoxTiersEnabled, "tier contents on at defaults");
            for (var family = 0; family < 3; family++)
            for (var tier = 0; tier < 5; tier++)
            {
                var box = (uint)(4400 + 5 * family + tier);
                Check.True(GiftPackPolicy.TryGetBoxTierDefinition(box, out var pack), $"{box} has tier contents");
                Check.Equal((uint)(4420 + family), pack.KeyItemId, $"{box} needs its family's key");
                Check.True(pack.Rewards.Length == 0 && pack.Picks is { Length: 1 } && pack.Picks[0].Count == family + 1,
                    $"{box}: one pick list, {family + 1} picks per open");
                var options = pack.Picks![0].Options;
                var unknown = options.Where(static o => !Known.Contains(o.ItemId) && !TestItemContent.Catalog.TryGet(o.ItemId, out _)).Select(static o => o.ItemId)
                    .Distinct().ToArray();
                Check.True(unknown.Length == 0, $"{box}: every item is known ({string.Join(",", unknown)})"); // an unknown id fails the open
                Check.True(options.All(static o => o.Quantity is >= 1 and <= 10 && o.Weight > 0), $"{box}: quantities 1-10, weights > 0");
                var endgame = options.Any(static o => o.ItemId is 4900 or 4259);
                Check.True(endgame == (tier == 4), $"{box}: Valour Laurels / Golden Gems only in the top boxes");
                Check.True(options.Where(static o => o.ItemId < 4000).All(static o => o.ClassMask is 1 or 2 or 4 or 8),
                    $"{box}: every gear entry is for one class");
                for (var profession = 0; profession < 4; profession++)
                {
                    var fits = options.Where(o => (o.ClassMask >> profession & 1) != 0).ToArray();
                    var total = fits.Sum(static o => o.Weight);
                    var gear = fits.Where(static o => o.ItemId < 4000).Sum(static o => o.Weight);
                    Check.Equal(GiftPackPolicy.BoxTierPickTotal, total, $"{box} class {profession}: pick weights add to 100%");
                    Check.Equal(GearShare[tier], gear, $"{box} class {profession}: gear share");
                    report.AppendLine($"{box} class {profession}: gear {100.0 * gear / total:F3}% over {fits.Count(static o => o.ItemId < 4000)} pieces; " +
                        string.Join(", ", fits.Where(static o => o.ItemId >= 4000).GroupBy(static o => (o.ItemId, o.Quantity))
                            .Select(g => $"{g.Key.ItemId}x{g.Key.Quantity} {100.0 * g.Sum(static o => o.Weight) / total:F3}%")));
                }
                if (tier >= 3)
                {
                    // Rare = Class Suit I-II, top = III-IV, for the opener's class only.
                    var want = tier == 3 ? new[] { ClassSuitTier.TierI, ClassSuitTier.TierII } : [ClassSuitTier.TierIII, ClassSuitTier.TierIV];
                    foreach (var o in options.Where(static o => o.ItemId < 4000))
                    {
                        var branch = ClassSuitConversionCatalog.Branches.FirstOrDefault(b => want.Any(t => b.ItemIdFor(t) == o.ItemId) &&
                            o.ClassMask == 1 << b.Profession);
                        Check.True(branch is not null, $"{box}: {o.ItemId} is a Class Suit {(tier == 3 ? "I-II" : "III-IV")} piece of its class");
                    }
                }
            }
            // Top box (lead 30 Nov): Class Suit IV is 1.75 % of a pick (1/19 of a III piece), III 33.25 %.
            GiftPackPolicy.TryGetBoxTierDefinition(4404, out var top);
            var warrior = top.Picks![0].Options.Where(static o => o.ClassMask == 1 && o.ItemId < 4000).ToArray();
            var iii = ClassSuitConversionCatalog.Branches.Where(static b => b.Profession == 0).Select(static b => b.TierIIIItemId).ToHashSet();
            var w3 = warrior.Where(o => iii.Contains(o.ItemId)).Average(static o => o.Weight);
            var w4 = warrior.Where(o => !iii.Contains(o.ItemId)).Average(static o => o.Weight);
            Check.True(Math.Abs(w3 / w4 - 19.0) < 0.2, "Class Suit IV pieces weigh 1/19 of III");
            foreach (var box in GiftPackPolicy.TopBoxes)
            {
                GiftPackPolicy.TryGetBoxTierDefinition(box, out var t);
                for (var profession = 0; profession < 4; profession++)
                {
                    var mask = 1 << profession;
                    var iv = ClassSuitConversionCatalog.Branches.Where(b => b.Profession == profession).Select(static b => b.TierIVItemId).ToHashSet();
                    var ivWeight = t.Picks![0].Options.Where(o => o.ClassMask == mask && iv.Contains(o.ItemId)).Sum(static o => o.Weight);
                    // Largest-remainder rounding moves at most one unit (0.001 %) per piece.
                    Check.True(Math.Abs(ivWeight - 1_750) <= 16, $"{box} class {profession}: Class Suit IV = 1.75% of a pick ({ivWeight})");
                }
            }
            Check.Equal(100, GiftPackPolicy.Split(100, [1, 1, 1]).Sum(), "Split is exact");

            // Off: the 31 Oct contents come back (the generated definitions, untouched).
            ServerRates.Install(ServerRatesSnapshot.Create([new(GiftPackPolicy.BoxTierRateKey, 0m)], 2, DateTimeOffset.UtcNow,
                "checks", "checks"));
            Check.True(!GiftPackPolicy.BoxTiersEnabled, "switch off");
            Check.True(ChestGearAttributes.TryGetProfileKey(4404, out var offKey) && offKey == "chest_iron_lv050",
                "switch off: the Iron Box keeps its old profile");
            ServerRates.ResetToDefaults();
            Check.True(ChestGearAttributes.TryGetProfileKey(4414, out var onKey) && onKey == "chest_pandora_lv140",
                "switch on: the Pandora Box rolls with chest_pandora_lv140");
            var path = Environment.GetEnvironmentVariable(ReportVariable);
            if (!string.IsNullOrWhiteSpace(path)) File.WriteAllText(path, report.ToString());
        }
        finally
        {
            ServerRates.ResetToDefaults();
        }
        return Task.CompletedTask;
    }
}
