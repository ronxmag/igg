using Godswar.Server.Domain.World.Content;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// GIFTCHAIN (the admin 2026-11-25, console eo7b): every Newbie Gift Bag holds the next one, so the quest-518 bag (3876)
// leads to the level-30 bag and its Parcel Stone; levels 1-50 hold the retail prizes (IGG guide acid=178). The Parcel
// Stone is sold by the Item Mall (2,999 Gold, captured) and the B-Gold Shop (2,999 B-Gold, appended).
internal static class GiftChainChecks
{
    public const string CheckName = "GIFTCHAIN Newbie Gift Bag chain and Parcel Stone in both malls";

    private static readonly uint[] Chain = [3876, 3877, 3878, 3879, 3880, 3881, 3882, 3883, 3884];

    public static Task RunAsync()
    {
        CheckChain();
        CheckRetailPrizes();
        CheckMalls();
        return Task.CompletedTask;
    }

    private static void CheckChain()
    {
        var templates = TestItemContent.Catalog;
        for (var index = 0; index < Chain.Length; index++)
        {
            var bag = Chain[index];
            Check.True(GiftPackPolicy.TryResolve(templates, bag, out var pack), $"{bag} opens as a gift pack");
            Check.Equal(index == 0 ? 1 : index * 10, pack.MinimumLevel, $"{bag} opens from its own level");
            var bags = pack.Rewards.Where(static r => Chain.Contains(r.ItemId)).ToArray();
            if (index + 1 < Chain.Length)
            {
                Check.True(bags.Length == 1 && bags[0].ItemId == Chain[index + 1] && bags[0].Quantity == 1 &&
                           bags[0].ClassMask == 15, $"{bag} holds exactly one next bag {Chain[index + 1]}, for every class");
            }
            else
            {
                Check.Equal(0, bags.Length, "the level-80 bag ends the chain");
            }

            Check.True(pack.Picks is null || pack.Picks.Length == 0, $"{bag} has fixed contents (no random pick)");
            Check.True(pack.Rewards.All(static r => r.Quantity is >= 1 and <= 99), $"{bag}: no reward stack above 99");
            // Skill books are published from SkillTalentSeeds.SkillBooks and Nameplate 1 (3820) from the database's
            // item_templates (present on live and the rig); neither is in the checks' pinned item catalog.
            var unknown = pack.Rewards.Where(r => !templates.TryGet(r.ItemId, out _) && r.ItemId != 3820 &&
                                                   !SkillTalentSeeds.SkillBooks.Any(b => b.ItemId == r.ItemId))
                .Select(static r => r.ItemId).ToArray();
            Check.True(unknown.Length == 0, $"{bag}: every reward is a known item (unknown: {string.Join(",", unknown)})");
            for (var profession = 0; profession < 4; profession++)
            {
                var rolled = GiftPackPolicy.RollRewards(pack, profession).ToList();
                Check.Equal(rolled.Count, rolled.Select(static r => r.ItemId).Distinct().Count(),
                    $"{bag}: class {profession} gets each reward once");
            }
        }
    }

    private static void CheckRetailPrizes()
    {
        static (uint, int)[] Common(uint bag)
        {
            Check.True(GiftPackPolicy.TryGetDefinitionForChecks(bag, out var pack), $"{bag} is defined");
            return [.. pack.Rewards.Where(static r => r.ClassMask == 15).Select(static r => (r.ItemId, r.Quantity))];
        }

        Check.True(Common(3876).SequenceEqual([(4501u, 1), (3877u, 1)]), "Lv. 1: Weak EXP Potion + Lv. 10 bag (+ a class book)");
        Check.True(Common(3877).SequenceEqual([(4109u, 1), (4202u, 1), (3878u, 1)]),
            "Lv. 10: Special Pet Shed, Level 3 Ruby + Lv. 20 bag (+ two class books)");
        Check.True(Common(3878).SequenceEqual([(3820u, 1), (4210u, 5), (3107u, 1), (4202u, 1), (3879u, 1)]),
            "Lv. 20: Nameplate 1, Level 1 Sapphire x5, pendant, Level 3 Ruby + Lv. 30 bag");
        Check.True(Common(3879).SequenceEqual([(3819u, 1), (4202u, 1), (4220u, 5), (4103u, 1), (3880u, 1)]),
            "Lv. 30: Sicilian Spell, Level 3 Ruby, Level 1 Emerald x5, PARCEL STONE + Lv. 40 bag");
        Check.True(Common(3880).SequenceEqual([(4506u, 1), (4202u, 1), (3881u, 1)]),
            "Lv. 40: Enduring Medium Exp Potion, Level 3 Ruby + Lv. 50 bag");
        Check.True(Common(3881).SequenceEqual([(4212u, 1), (4222u, 1), (4230u, 50), (4202u, 1), (4506u, 3), (3882u, 1)]),
            "Lv. 50: Level 3 Sapphire, Level 3 Emerald, Level 1 Crystal x50, Level 3 Ruby, Enduring Medium Exp x3 + Lv. 60 bag");

        // The original zh_cn client text asks for 3, 5, 5, 5, 3, 6 free cells (Novice1-6): what each class receives.
        int[] cells = [3, 5, 5, 5, 3, 6];
        for (var index = 0; index < cells.Length; index++)
        {
            Check.True(GiftPackPolicy.TryGetDefinitionForChecks(Chain[index], out var pack), $"{Chain[index]} is defined");
            for (var profession = 0; profession < 4; profession++)
            {
                Check.Equal(cells[index], GiftPackPolicy.RollRewards(pack, profession).Count(),
                    $"{Chain[index]}: class {profession} needs the free cells the original client text names");
            }
        }

        Check.True(GiftPackPolicy.TryGetDefinitionForChecks(3879, out var thirty) &&
                   thirty.Rewards.Count(static r => r.ItemId == PacketBuilder.ParcelStoneItemId) == 1,
            "only the level-30 bag of the chain holds the Parcel Stone, once");
        Check.Equal(1, Chain.Count(bag => GiftPackPolicy.TryGetDefinitionForChecks(bag, out var pack) &&
                                          pack.Rewards.Any(static r => r.ItemId == PacketBuilder.ParcelStoneItemId)),
            "one Parcel Stone in the whole chain");
    }

    private static void CheckMalls()
    {
        foreach (var camp in new[] { GameDefaults.AthensCamp, GameDefaults.SpartaCamp })
        {
            Check.True(PacketBuilder.TryResolveMallCatalogOfferByItem(camp, PacketBuilder.ParcelStoneItemId, out var gold) &&
                       gold.UnitPrice == 2_999 && gold.Currency == CapitalNpcShopCurrency.Gold,
                $"camp {camp}: the Item Mall sells the Parcel Stone for 2,999 Gold");
        }

        var compiled = PacketBuilder.DescribeCompiledCapitalShop(CapitalNpcServiceKind.BindingGoldShop)
            .Select(static row => System.Text.Json.JsonSerializer.SerializeToElement(row)).ToList();
        var stones = compiled.Where(static row => row.GetProperty("item").GetUInt32() == PacketBuilder.ParcelStoneItemId).ToList();
        Check.Equal(1, stones.Count, "the B-Gold Shop's compiled shelf (the editor's view) lists the Parcel Stone once");
        Check.Equal(2_999u, stones[0].GetProperty("price").GetUInt32(), "B-Gold Shop Parcel Stone price");
        Check.Equal(1, stones[0].GetProperty("category").GetInt32(), "on the consumables tab (category 1)");
        Check.Equal(4, stones[0].GetProperty("currency").GetInt32(), "the tab's currency byte is 4 (B-Gold)");
        Check.Equal(1, stones[0].GetProperty("bound").GetInt32(), "bought with B-Gold, so bound like the rest of the shelf");
        Check.Equal(116, compiled.Count, "the 115 captured listings are all still there, plus the stone");

        var index = compiled.Where(static row => row.GetProperty("category").GetInt32() == 1).ToList()
            .FindIndex(static row => row.GetProperty("item").GetUInt32() == PacketBuilder.ParcelStoneItemId);
        Check.True(PacketBuilder.TryResolveCapitalNpcShopOffer(CapitalNpcServiceKind.BindingGoldShop, 1, index,
                PacketBuilder.ParcelStoneItemId, out var offer) &&
            offer.UnitPrice == 2_999 && offer.Currency == CapitalNpcShopCurrency.BindingGold,
            "a B-Gold Shop purchase of that listing charges 2,999 B-Gold (same bytes as the window)");
        Check.True(!PacketBuilder.TryResolveCapitalNpcShopOffer(CapitalNpcServiceKind.BindingGoldShop, 1, index,
                4230, out _), "the listing index does not resolve for another item");
    }
}
