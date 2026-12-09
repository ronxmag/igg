using System.Buffers.Binary;
using System.Text.Json;
using Godswar.Server.Application.Pets;
using Godswar.Server.Application.Rates;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Infrastructure.Items;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// WARDROBE-JADES (the admin bt2 o1): items, Tool-cell admission, look resolver, client build gate, Pet Manager trade shape.
internal static class WardrobeJadeChecks
{
    public const string CheckName =
        "WARDROBE-JADES: 45 Tool-cell jades, slot 13 for jades only, borrowed look in 10237/10248/10286 only, build gate, trade page";

    private const int OwnerId = 990_026;

    public static Task RunAsync()
    {
        ServerRates.ResetToDefaults();
        PetWardrobeLooks.ClearForChecks();
        try
        {
            CheckCatalogAndItems();
            CheckAdmission();
            CheckRatesAndGate();
            CheckLook();
            CheckToolCellPayloads();
            CheckPetManagerPage();
            CheckTradeEvidence();
        }
        finally
        {
            ServerRates.ResetToDefaults();
            PetWardrobeLooks.ClearForChecks();
        }
        return Task.CompletedTask;
    }

    private static void CheckCatalogAndItems()
    {
        foreach (var species in PetSpeciesCatalog.All)
        {
            var wardrobe = PetWardrobeJadeCatalog.ItemIdFor(checked((short)species.Type));
            Check.True(
                PetWardrobeJadeCatalog.TryGetForMagicJade(species.MagicJadeItemId, out var traded) &&
                traded == wardrobe &&
                PetWardrobeJadeCatalog.TryGetLookSpecies(wardrobe, out var look) && look == species.Type,
                $"Magic Jade {species.MagicJadeItemId} trades into Wardrobe Jade {wardrobe} drawn as species {species.Type}");
        }
        Check.Equal(PetSpeciesCatalog.SpeciesCount, PetWardrobeJadeCatalog.SpeciesCount, "one Wardrobe Jade per stock species");
        Check.True(!PetWardrobeJadeCatalog.TryGetForMagicJade(11096, out _), "Bloodfang's jade (11096) has no Wardrobe Jade");
        Check.True(!PetWardrobeJadeCatalog.IsWardrobeJade(7000) && !PetWardrobeJadeCatalog.IsWardrobeJade(7003) &&
                   !PetWardrobeJadeCatalog.IsWardrobeJade(11149) && !PetWardrobeJadeCatalog.IsWardrobeJade(11195),
            "Deer Horn, Owl and the neighbours are not Wardrobe Jades");

        var seeds = PetWardrobeJadeItemContentBaseline.ItemTemplates;
        Check.Equal(45, seeds.Count, "45 Wardrobe Jade templates");
        var otherIds = ItemTemplateSeeds.All.Select(static s => s.Id)
            .Concat(PetItemContentBaseline.ItemTemplates.Select(static s => s.Id))
            .Concat(GearTierItemSeeds.All.Select(static s => s.Id))
            .Concat(ClientCatalogItemContentBaseline.ItemTemplates.Select(static s => s.Id))
            .ToHashSet();
        foreach (var seed in seeds)
        {
            var species = PetSpeciesCatalog.All.Single(s => PetWardrobeJadeCatalog.ItemIdFor((short)s.Type) == seed.Id);
            using var document = JsonDocument.Parse(seed.StatsJson);
            var stats = document.RootElement;
            Check.True(
                seed.Kind == "create" && seed.EquipmentSlot == EquipmentSlots.Create &&
                seed.DisplayName == "Wardrobe Jade: " + species.DisplayName &&
                seed.NameKey == $"WardrobeJade{seed.Id}" &&
                seed.ClassIds.Length == 0 && seed.MinLevel is null && seed.MaxLevel is null &&
                seed.Icon == PetMagicJadeItemContentBaseline.Icon &&
                stats.GetProperty("Type").GetString() == "create" &&
                stats.GetProperty("Overlap").GetString() == "1" &&
                stats.GetProperty("BindType").GetString() == "2" &&
                stats.GetProperty("ID").GetString() == seed.Id.ToString(),
                $"Wardrobe Jade {seed.Id} is a create/slot-13 item, stack 1, bind when equipped");
            Check.True(!otherIds.Contains(seed.Id), $"Wardrobe Jade {seed.Id} collides with no other reviewed item");
            Check.True(ItemStackRule.ClampCap(1) <= 99, "stack cap rule untouched");
        }
        Check.True(!EquipmentSlots.IsEquipmentKind("create"),
            "create is not a gear kind (no forge, enhancement, holy stone, decompose or sort as gear)");
    }

    private static void CheckAdmission()
    {
        var content = TestItemContent.Content;
        Check.True(EquipmentSlots.TryGetAuthoritativeSlot(content.Templates, 11161, out var slot) && slot == EquipmentSlots.Create,
            "a Wardrobe Jade belongs in the Tool cell (slot 13)");
        Check.True(EquipmentSlots.TryGetAuthoritativeSlot(content.Templates, 7000, out var hornSlot) &&
                   hornSlot == EquipmentSlots.Create &&
                   !EquipmentSlots.TryGetAuthoritativeSlot(content.Templates, 7002, out _),
            "DEER-HORN-FASHION: the Deer Horn routes to the Tool cell; the Owl still has no equipment slot");
        var equipment = GameDefaults.DefaultEquipment(1);
        Check.True(EquipmentEligibility.ValidateEquip(content, 1, 1, equipment, 11161, EquipmentSlots.Create).Allowed,
            "a level-1 character of any class may put a Wardrobe Jade in the Tool cell");
        Check.True(!EquipmentEligibility.ValidateEquip(content, 1, 200, equipment, 11161, EquipmentSlots.Stylish).Allowed,
            "a Wardrobe Jade never goes into the Fashion cell");
        Check.True(!EquipmentEligibility.ValidateEquip(content, 1, 200, equipment, 7000, EquipmentSlots.Create).Allowed,
            "DEER-HORN-FASHION: with item.deer_horn_fashion at its default 0 the Tool cell refuses the Deer Horn");
        Check.True(!EquipmentEligibility.ValidateEquip(content, 1, 200, equipment, 7002, EquipmentSlots.Create).Allowed,
            "the Owl is still refused by the Tool cell");
        Check.True(EquipmentEligibility.ValidateUnequip(1, equipment, EquipmentSlots.Create).Allowed,
            "taking a jade out of the Tool cell is always allowed");
        Check.Equal(-1, EquipmentSlots.ResolveSlotForItem(content.Templates, 11161, 14), "slot 14 (Pet cell) stays refused");
    }

    private static void CheckRatesAndGate()
    {
        Check.True(!PetWardrobeJadePolicy.IsEnabled, "Wardrobe Jades are off by default");
        Check.True(!PetWardrobeJadePolicy.ClientCanShow(4_108_050) && !PetWardrobeJadePolicy.ClientSupports(4_108_050),
            "minimum build 0 = no client gets Tool-cell data");
        foreach (var key in new[] { PetWardrobeJadePolicy.SwitchKey, PetWardrobeJadePolicy.MinimumBuildKey })
        {
            Check.True(ServerRateCatalog.Get(key).Key == key && ServerRateCatalog.Get(key).DefaultValue == 0m, $"{key} is a catalogued hot rate, default 0");
        }
        Install(switchOn: true);
        Check.True(PetWardrobeJadePolicy.ClientSupports(4_108_050) && PetWardrobeJadePolicy.ClientCanShow(4_108_052),
            "1.5.14 (4108050) and later can trade, equip and see the Tool cell");
        Check.True(!PetWardrobeJadePolicy.ClientCanShow(4_108_048) && !PetWardrobeJadePolicy.ClientCanShow(null) &&
                   !PetWardrobeJadePolicy.ClientCanShow(Godswar.Server.Game.ClientBuildPolicy.StockBuild),
            "1.5.13, unknown builds and the stock build get no Tool-cell data");
        Install(switchOn: false);
        Check.True(PetWardrobeJadePolicy.ClientCanShow(4_108_050) && !PetWardrobeJadePolicy.ClientSupports(4_108_050),
            "switch off: no trade or new equip, but a jade already in the Tool cell stays visible (and can be taken out)");
    }

    private static void CheckLook()
    {
        var owner = Owner(withJade: true);
        var pet = Pet(carried: true, summoned: true);
        Check.True(PetWardrobeLooks.Track(owner), "tracking a Tool-cell jade records the look");
        Install(switchOn: false);
        Check.Equal((byte)1, PetWardrobeLooks.DisplaySpecies(pet), "switch off: the real species is drawn");
        Install(switchOn: true);
        Check.Equal((byte)12, PetWardrobeLooks.DisplaySpecies(pet), "switch on: the Blue Crystal Dragon look is drawn");
        Check.Equal((byte)1, PetWardrobeLooks.DisplaySpecies(pet with { IsCarried = false, IsSummoned = false }),
            "a pet left in the shed keeps its real look");
        Check.Equal((byte)1, PetWardrobeLooks.DisplaySpecies(pet with { ContributesToCharacter = true }),
            "an owner-merged pet keeps its real look");
        Check.Equal((byte)1, PetWardrobeLooks.DisplaySpecies(pet with { OwnerCharacterId = OwnerId + 1 }),
            "another owner's pet keeps its real look");

        var presence = PacketBuilder.PetWorldPresence(pet, 0x1234);
        Check.Equal((byte)12, presence[12], "10248 world presence carries the look for observers");
        var refresh = PacketBuilder.PetAppearanceRefresh(PetContentTestCatalog.Instance, pet);
        Check.Equal((byte)12, refresh[68], "10286 carries the look");
        var list = PacketBuilder.OwnedPetList(PetContentTestCatalog.Instance, [pet], 3);
        var real = PacketBuilder.OwnedPetList(PetContentTestCatalog.Instance, [pet with { OwnerCharacterId = OwnerId + 1 }], 3);
        var differing = Enumerable.Range(0, list.Length).Where(i => list[i] != real[i]).ToArray();
        Check.True(list.Length == real.Length && differing.Length == 1 && list[differing[0]] == 12 && real[differing[0]] == 1,
            "10237 differs from the real record in the species byte only (food kind, skills and stats stay real)");

        Check.True(PetWardrobeLooks.Track(Owner(withJade: false)), "taking the jade out clears the look");
        Check.Equal((byte)1, PetWardrobeLooks.DisplaySpecies(pet), "after unequip the real species is drawn again");
    }

    private static void CheckToolCellPayloads()
    {
        var with = Owner(withJade: true);
        var without = Owner(withJade: false);
        Check.True(PacketBuilder.EnterMain(with).SequenceEqual(PacketBuilder.EnterMain(without)),
            "an old client's enter packet carries no Tool-cell item");
        Check.True(!PacketBuilder.EnterMain(with, includeToolCell: true).SequenceEqual(PacketBuilder.EnterMain(without, includeToolCell: true)),
            "a 1.5.14 client's enter packet carries the Tool-cell item");
        Check.True(PacketBuilder.PlayerWorldSpawn(with, 0x55).SequenceEqual(PacketBuilder.PlayerWorldSpawn(without, 0x55)),
            "observers never receive the Tool-cell item");
        Check.True(PacketBuilder.EquipmentItemSnapshot(with, 0x55u).SequenceEqual(PacketBuilder.EquipmentItemSnapshot(without, 0x55u)),
            "bulk equipment snapshots never carry the Tool-cell item");
        Check.True(PacketBuilder.QuickEquipWornIdentities(with).Count() == PacketBuilder.QuickEquipWornIdentities(without).Count() &&
                   PacketBuilder.QuickEquipWornIdentities(with, includeToolCell: true).Count() ==
                       PacketBuilder.QuickEquipWornIdentities(without).Count() + 1,
            "worn identities name the Tool cell only for a 1.5.14 client");
    }

    private static void CheckPetManagerPage()
    {
        var root = PetManagerProtocol.InitialMenuSubIds;
        Check.True(PetManagerProtocol.MenuWithWardrobeTrade(root, clientSupports: true).SequenceEqual([.. root, 12]),
            "a supporting client gets root option 12");
        Check.True(PetManagerProtocol.MenuWithWardrobeTrade(root, clientSupports: false).SequenceEqual(root),
            "an old client keeps the stock 11 options");
        Check.True(PetManagerProtocol.TryGetInformationPage(PetManagerProtocol.WardrobeTradeMenuSubId, out var page) &&
                   page.SequenceEqual([170]), "root 12 opens page 170");
        var args = Enumerable.Repeat(-1, PetManagerProtocol.FunctionArgumentCount).ToArray();
        args[0] = 0;
        args[6] = 105; // bag page 1, cell 5
        Check.True(PetManagerProtocol.TryResolveWardrobeTradeMutation(31, 12, args, out var slot) && slot == 29,
            "the trade confirmation resolves the selected bag cell");
        Check.True(!PetManagerProtocol.TryResolveWardrobeTradeMutation(31, 8, args, out _) &&
                   !PetManagerProtocol.TryResolveWardrobeTradeMutation(36, 12, args, out _),
            "only dialog 31 root 12 is the trade (Change Appearance stays root 8)");
        Check.True(!PetManagerProtocol.TryResolveAppearanceChangeMutation(31, 12, args, out _),
            "the trade never reaches the permanent appearance change");
        Check.True(new[] { 170, 171, 172, 173, 174 }.All(id => id % 100 != 21),
            "page ids avoid the client's mod-100 == 21 merge text");
    }

    private static void CheckTradeEvidence()
    {
        var ok = new PetManagerUtilityEvidence(PetManagerUtilityOperation.TradeWardrobeJade, 0, 11161, 42, 5, 0, 0, null);
        Check.True(ok.IsValid && ok.MatchesStatus(PetDurableReceiptStatus.PetWardrobeJadeTraded),
            "a trade receipt names the Wardrobe Jade and its bag cell, no pet");
        Check.True(!(ok with { ItemTemplateId = 11061 }).MatchesStatus(PetDurableReceiptStatus.PetWardrobeJadeTraded),
            "a trade receipt that names a Magic Jade as the result is refused");
        var rejected = new PetManagerUtilityEvidence(PetManagerUtilityOperation.TradeWardrobeJade, 0, 0, 0, 5, 0, 0, null);
        Check.True(rejected.MatchesStatus(PetDurableReceiptStatus.PetManagerMaterialNotFound) &&
                   rejected.MatchesStatus(PetDurableReceiptStatus.PetManagerBagFull),
            "missing-jade and bag-full refusals are valid trade receipts");
    }

    private static void Install(bool switchOn) =>
        ServerRates.Install(ServerRatesSnapshot.Create([
            KeyValuePair.Create(PetWardrobeJadePolicy.SwitchKey, switchOn ? 1m : 0m),
            KeyValuePair.Create(PetWardrobeJadePolicy.MinimumBuildKey, 4_108_050m)], 1, DateTimeOffset.UtcNow, "check", "test"));

    private static GameCharacter Owner(bool withJade)
    {
        var equipment = GameDefaults.DefaultEquipment(1);
        if (withJade)
        {
            equipment = EquipmentSlots.SetSlot(equipment, 1, EquipmentSlots.Create, "[11161,,,,,,0,1,0,1,0,0]");
        }
        return new GameCharacter { Id = OwnerId, AccountId = 13, Name = "WardrobeOwner", Profession = 1, Equipment = equipment };
    }

    private static PetBootstrapSnapshot Pet(bool carried, bool summoned)
    {
        var growth = PetGrowthPolicy.Distribute(PetAptitude.Godly, 50m, new Random(50));
        var savvy = PetInitialSavvyPolicy.Distribute(PetAptitude.Godly, 3_500, new Random(3_500));
        return PetEggHatchProtocolChecks.CreatePet(savvy, growth) with
        {
            OwnerCharacterId = OwnerId,
            SpeciesId = 1,
            IsCarried = carried,
            IsSummoned = summoned,
            ContributesToCharacter = false,
            ActivityState = "owned"
        };
    }
}
