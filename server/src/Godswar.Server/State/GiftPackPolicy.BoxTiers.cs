using System.Collections.Frozen;

namespace Godswar.Server.State;

/// <summary>
/// BOXES-TIER (the admin la3b o1, 28 Nov 2026 = Development/answers-2026-11-27/PROPOSALS.md section 1, option A): what the
/// Iron Boxes (4400-4404), Minoan Chests (4405-4409) and Pandora Boxes (4410-4414) give. Five tiers per family, matched
/// to the monsters that drop them by the data step Development/boxes-2026-11-28/sql/10-box-tiers.sql:
/// Rusty Lv1-49, Delicate/Decent Lv50-79, Classic Lv80-104, Rare Lv105-139 and the top box (Iron Box, Minoan Chest,
/// Pandora Box) Lv140+. Picks per open as before: Iron 1, Minoan 2, Pandora 3. One key per open, as before.
/// Shares are per pick and the same for every class: gear is listed per class (ClassMask = that class only), so a class
/// with fewer pieces gets the same gear share. Valour Laurels and Golden Gems are only in the top boxes. No quantity is
/// above 10. Shares are the proposal's numbers (GENERATED, not retail). Gear rolls 3-4 bonus stats (CHEST-GEAR).
/// Hot rate <c>box.tier_contents</c> (default 1): 0 = the 31 Oct contents of GiftPackPolicy.Generated.cs, next open.
/// </summary>
internal static partial class GiftPackPolicy
{
    public const string BoxTierRateKey = "box.tier_contents";

    /// <summary>Every pick's weights add up to this (1 = 0.001 %).</summary>
    internal const int BoxTierPickTotal = 100_000;

    internal static readonly uint[] TopBoxes = [4404, 4409, 4414];

    public static bool BoxTiersEnabled => Application.Rates.ServerRates.Current.Get(BoxTierRateKey) >= 1m;

    private static readonly Lazy<FrozenDictionary<uint, GiftPackDefinition>> BoxTierPacks = new(BuildBoxTierPacks);

    /// <summary>The tier contents of a box (whatever the switch says). Checks and the switch read this.</summary>
    internal static bool TryGetBoxTierDefinition(uint boxId, out GiftPackDefinition pack) =>
        BoxTierPacks.Value.TryGetValue(boxId, out pack!);

    // A share of a pick: items split evenly (the largest remainder takes the odd units), the same quantity each.
    private readonly record struct Share(int Weight, int Quantity, uint[] Items);

    private static readonly uint[] Dust = [9900, 9901, 9902, 9903, 9904, 9905, 9906, 9907, 9908, 9910, 9911, 9912, 9913, 9914, 9915];

    // Per tier: the gear share (thousandths of a per cent) and the other shares. Lower tiers keep their 31 Oct gear
    // (Lv1-100 common gear); Rare = Class Suit I and II; top = Class Suit III 33.25 %, IV 1.75 % of a pick (lead 30 Nov: about 1 % IV
    // per Bahamut kill; each IV piece weighs 1/19 of a III piece).
    private static (int Gear, Share[] Others) TierShares(int tier) => tier switch
    {
        0 => (45_000, [ // Rusty (Lv1-49)
            new(25_000, 1, [4200, 4201, 4210, 4211, 4220, 4221]),        // Level 1-2 Ruby, Sapphire, Emerald
            new(10_000, 2, Dust),                                         // Enhancement dust x2
            new(5_000, 1, [4500]),                                        // Primary EXP Potion
            new(15_000, 10, [4001, 4031])]),                              // Medium Healing / Mana Potion x10
        1 => (45_000, [ // Delicate / Decent (Lv50-79)
            new(25_000, 1, [4201, 4211, 4221, 4202, 4212, 4222]),        // Level 2-3 gems
            new(10_000, 2, Dust),
            new(5_000, 1, [4500]),
            new(15_000, 10, [4003, 4033])]),                              // Large Healing / Mana Potion x10
        2 => (45_000, [ // Classic (Lv80-104)
            new(20_000, 1, [4202, 4212, 4222, 4232]),                    // Level 3 gems and crystal
            new(5_000, 1, [4214, 4224]),                                  // Level 4 Sapphire / Emerald Pieces
            new(10_000, 2, Dust),
            new(3_000, 1, [4180]),                                        // Talent Stone 1
            new(4_000, 1, [4500]),
            new(13_000, 10, [4010, 4040])]),                              // Super Healing / Mana Potion x10
        3 => (40_000, [ // Rare (Lv105-139)
            new(12_000, 1, [4202, 4212, 4222, 4232]),                    // Level 3 gems
            new(8_000, 1, [4214, 4224]),                                  // Level 4 gem pieces
            new(10_000, 3, Dust),
            new(8_000, 1, [9020, 9021]),                                  // Holy Box I, II
            new(6_000, 1, [4180]),                                        // Talent Stone 1
            new(6_000, 1, [10130, 10131]),                                // Morning Dew 1-2
            new(6_000, 10, [4010, 4040]),
            new(4_000, 1, [4500])]),
        _ => (35_000, [ // top box (Lv140+); gear = Class Suit III 33.25 % + IV 1.75 %
            new(15_000, 1, [4213, 4223, 4233]),                          // Level 4 gems
            new(8_000, 1, [4216, 4226, 4235]),                            // Level 5 gem pieces
            new(1_000, 1, [4215, 4225, 4234]),                            // Level 5 gems
            new(8_000, 1, [9022, 9023]),                                  // Holy Box III, IV
            new(6_000, 1, [4181]),                                        // Talent Stone 2
            new(2_000, 1, [4182]),                                        // Talent Stone 3
            new(6_000, 1, [10132, 10133]),                                // Morning Dew 3-4
            new(5_000, 1, [9040, 9041]),                                  // Eclipse Stone 1-2
            new(7_000, 5, Dust),
            new(3_000, 1, [4506]),                                        // Enduring Medium EXP Potion
            new(1_000, 1, [4900]), new(1_000, 2, [4900]),                // Valour Laurel x1 or x2
            new(500, 1, [4259]),                                          // Golden Gem
            new(1_500, 10, [4010, 4040])]),
    };

    private static FrozenDictionary<uint, GiftPackDefinition> BuildBoxTierPacks()
    {
        var packs = new Dictionary<uint, GiftPackDefinition>();
        var generated = GeneratedPacks.ToDictionary(static pair => pair.Key, static pair => pair.Value);
        for (var family = 0; family < 3; family++)
        for (var tier = 0; tier < 5; tier++)
        {
            var boxId = (uint)(4400 + 5 * family + tier);
            var (gearShare, rest) = TierShares(tier);
            var options = new List<GiftPackReward>();
            foreach (var share in rest)
                options.AddRange(Split(share.Weight, share.Items.Select(_ => 1).ToArray())
                    .Select((weight, n) => new GiftPackReward(share.Items[n], share.Quantity, Weight: weight)));
            for (var profession = 0; profession < 4; profession++)
                options.AddRange(GearFor(tier, profession, boxId, generated, gearShare));
            var picks = family + 1;
            packs[boxId] = new(0, [], [new GiftPackPick(picks, [.. options.Where(static o => o.Weight > 0)])],
                KeyItemId: (uint)(4420 + family));
        }
        return packs.ToFrozenDictionary();
    }

    // One class's gear: today's gear of the box for the lower tiers, Class Suit pieces for Rare and the top box.
    private static IEnumerable<GiftPackReward> GearFor(int tier, int profession, uint boxId,
        IReadOnlyDictionary<uint, GiftPackDefinition> generated, int share)
    {
        var mask = (byte)(1 << profession);
        (uint Item, uint Male, int Ratio)[] gear;
        if (tier <= 2)
        {
            gear = (generated[boxId].Picks ?? []).SelectMany(static pick => pick.Options)
                .Where(o => o.ItemId < 4000 && (o.ClassMask & mask) != 0)
                .DistinctBy(static o => o.ItemId).Select(static o => (o.ItemId, o.MaleItemId, 1)).ToArray();
        }
        else
        {
            var branches = ClassSuitConversionCatalog.Branches.Where(b => b.Profession == profession).ToArray();
            gear = tier == 3
                ? branches.SelectMany(static b => new[] { (b.TierIItemId, 0u, 1), (b.TierIIItemId, 0u, 1) }).ToArray()
                : branches.SelectMany(static b => new[] { (b.TierIIIItemId, 0u, 19), (b.TierIVItemId, 0u, 1) }).ToArray();
        }
        var weights = Split(share, gear.Select(static g => g.Ratio).ToArray());
        for (var n = 0; n < gear.Length; n++)
            yield return new(gear[n].Item, 1, gear[n].Male, mask, weights[n]);
    }

    /// <summary>Splits <paramref name="total"/> in proportion to <paramref name="ratios"/>, exactly (largest remainder).</summary>
    internal static int[] Split(int total, int[] ratios)
    {
        if (ratios.Length == 0) return [];
        var sum = ratios.Sum();
        var exact = ratios.Select(r => (double)total * r / sum).ToArray();
        var result = exact.Select(static e => (int)Math.Floor(e)).ToArray();
        var left = total - result.Sum();
        foreach (var n in Enumerable.Range(0, ratios.Length).OrderByDescending(n => exact[n] - result[n]).ThenBy(static n => n).Take(left))
            result[n]++;
        return result;
    }
}
