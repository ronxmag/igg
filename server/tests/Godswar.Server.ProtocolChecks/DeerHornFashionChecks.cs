using System.Buffers.Binary;
using Godswar.Server.Application.Items;
using Godswar.Server.Application.Pets;
using Godswar.Server.Application.Rates;
using Godswar.Server.Game;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// DEER-HORN-FASHION (the admin, 5 Dec 2026): the Christmas Deer Horn (7000/7001) in the Tool cell (slot 13) draws the
// reindeer head 9000 at 0x27D9 index 0, behind item.deer_horn_fashion; look only, no stats; the Owl stays refused.
internal static class DeerHornFashionChecks
{
    public const string CheckName =
        "DEER-HORN-FASHION: Deer Horn 7000/7001 in the Tool cell draws head 9000 (switch, Fashion shown), no stats, Owl refused";

    private const int OwnerId = 990_027;
    private const uint HelmetId = 2443;
    private const string HornEntry = "[7000,,,,,,0,1,1,1,0]";

    public static Task RunAsync()
    {
        ServerRates.ResetToDefaults();
        PetWardrobeLooks.ClearForChecks();
        try
        {
            CheckRate();
            CheckAdmission();
            CheckLook();
            CheckToolCellPayloads();
            CheckStats();
        }
        finally
        {
            ServerRates.ResetToDefaults();
            PetWardrobeLooks.ClearForChecks();
        }
        return Task.CompletedTask;
    }

    private static void CheckRate()
    {
        Check.True(ServerRateCatalog.TryGet(DeerHornFashion.SwitchKey, out var definition) &&
                   definition.DefaultValue == 0m && definition.MinimumValue == 0m && definition.MaximumValue == 1m &&
                   definition.Kind == ServerRateKind.Absolute,
            "item.deer_horn_fashion is a catalogued 0/1 hot rate, default 0");
        Check.True(!DeerHornFashion.IsEnabled, "Deer Horn fashion is off by default");
        Install(switchOn: true);
        Check.True(DeerHornFashion.IsEnabled, "rate 1 turns Deer Horn fashion on");
        Install(switchOn: false);
        Check.True(!DeerHornFashion.IsEnabled, "rate 0 turns it off");
        Check.True(DeerHornFashion.IsDeerHorn(7000) && DeerHornFashion.IsDeerHorn(7001) &&
                   !DeerHornFashion.IsDeerHorn(7002) && !DeerHornFashion.IsDeerHorn(7003) &&
                   !DeerHornFashion.IsDeerHorn(9000) && !DeerHornFashion.IsDeerHorn(11161),
            "only 7000/7001 are Deer Horns (Owl, the head item 9000 and Wardrobe Jades are not)");
    }

    private static void CheckAdmission()
    {
        var content = TestItemContent.Content;
        var equipment = GameDefaults.DefaultEquipment(1);
        foreach (var horn in new uint[] { 7000, 7001 })
        {
            Check.True(EquipmentSlots.TryGetAuthoritativeSlot(content.Templates, horn, out var slot) && slot == EquipmentSlots.Create,
                $"Deer Horn {horn} routes to the Tool cell whatever the switch says");
            Install(switchOn: false);
            Check.True(!EquipmentEligibility.ValidateEquip(content, 1, 1, equipment, horn, EquipmentSlots.Create).Allowed,
                $"switch 0: the Tool cell refuses Deer Horn {horn}");
            Install(switchOn: true);
            Check.True(EquipmentEligibility.ValidateEquip(content, 1, 1, equipment, horn, EquipmentSlots.Create).Allowed,
                $"switch 1: the Tool cell takes Deer Horn {horn} (any class, level 1)");
            Check.True(!EquipmentEligibility.ValidateEquip(content, 1, 200, equipment, horn, EquipmentSlots.Head).Allowed &&
                       !EquipmentEligibility.ValidateEquip(content, 1, 200, equipment, horn, EquipmentSlots.Stylish).Allowed,
                $"Deer Horn {horn} goes nowhere but the Tool cell");
        }
        foreach (var owl in new uint[] { 7002, 7003 })
        {
            Check.True(!EquipmentSlots.TryGetAuthoritativeSlot(content.Templates, owl, out _) &&
                       !EquipmentEligibility.ValidateEquip(content, 1, 200, equipment, owl, EquipmentSlots.Create).Allowed,
                $"switch 1: the Owl {owl} is still refused");
        }
        Check.True(EquipmentEligibility.ValidateEquip(content, 1, 1, equipment, 11161, EquipmentSlots.Create).Allowed,
            "a Wardrobe Jade still fits the Tool cell");
        Check.True(EquipmentEligibility.ValidateUnequip(1, equipment, EquipmentSlots.Create).Allowed,
            "taking a horn out of the Tool cell is always allowed");

        // The StorageItem router (the stock client's equipmentSlot=13 bagItem=7000 drag).
        var owner = Owner(hornInToolCell: false, hornInBag: true);
        Install(switchOn: true);
        Check.True(EquipmentBagTransferAction.Equip ==
            GameClientHandler.ResolveEquipmentBagTransferAction(content.Templates, owner, EquipmentSlots.Create, 12),
            "StorageItem slot 13 <- bag Deer Horn is an equip (no longer 'transfer ignored')");
        Install(switchOn: false);
        Check.True(EquipmentBagTransferAction.Equip ==
            GameClientHandler.ResolveEquipmentBagTransferAction(content.Templates, owner, EquipmentSlots.Create, 12),
            "switch 0: routed to the equip path, which ValidateEquip refuses (the item stays in the bag)");
        var wearing = Owner(hornInToolCell: true, hornInBag: false);
        Check.True(EquipmentBagTransferAction.Unequip ==
            GameClientHandler.ResolveEquipmentBagTransferAction(content.Templates, wearing, EquipmentSlots.Create, 12),
            "switch 0: dragging the horn out of the Tool cell is an unequip");
        var owlInBag = Owner(hornInToolCell: false, hornInBag: false);
        owlInBag.KitBag = KitBagSlots.SetSlot(owlInBag.KitBag, 12, "[7002,,,,,,0,1,1,1,0]");
        Install(switchOn: true);
        Check.True(EquipmentBagTransferAction.Reject ==
            GameClientHandler.ResolveEquipmentBagTransferAction(content.Templates, owlInBag, EquipmentSlots.Create, 12),
            "the Owl dragged to the Tool cell is still rejected");
    }

    private static void CheckLook()
    {
        var catalog = TestItemContent.Content.FashionAppearances;
        var plain = Owner(hornInToolCell: false, hornInBag: false);
        var horned = Owner(hornInToolCell: true, hornInBag: false);

        Install(switchOn: true);
        Check.Equal(DeerHornFashion.LookItemId, Head(PacketBuilder.EquipmentVisualRefresh(horned, 0x901u, catalog)),
            "horn in slot 13, switch on, Fashion shown: index 0 = 9000");
        Check.Equal(DeerHornFashion.LookItemId, Head(PacketBuilder.EquipmentVisualRefresh(horned)),
            "the self (local object) refresh draws 9000 too");
        var withHorn = PacketBuilder.EquipmentVisualRefresh(horned, 0x901u, catalog);
        var without = PacketBuilder.EquipmentVisualRefresh(plain, 0x901u, catalog);
        Check.True(withHorn.AsSpan(20).SequenceEqual(without.AsSpan(20)) && withHorn.AsSpan(0, 16).SequenceEqual(without.AsSpan(0, 16)),
            "only index 0 changes; every other part, hair and gender stay");
        Check.Equal(HelmetId, Head(without), "no horn: the real helmet is drawn");

        horned.FashionHidden = true;
        Check.Equal(DeerHornFashion.LookItemId, Head(PacketBuilder.EquipmentVisualRefresh(horned, 0x901u, catalog)),
            "no fashion item: Show unticked (the stock client's login default) still draws 9000");
        horned.FashionHidden = false;
        Install(switchOn: false);
        Check.Equal(HelmetId, Head(PacketBuilder.EquipmentVisualRefresh(horned, 0x901u, catalog)),
            "switch 0: the real helmet is drawn (a horn already in the cell stays, look off)");

        // A fashion outfit's own cap part (Christmas fashion 8068 draws cap 8061) is replaced too.
        Install(switchOn: true);
        var dressed = Owner(hornInToolCell: true, hornInBag: false);
        dressed.Equipment = EquipmentSlots.SetSlot(dressed.Equipment, dressed.Profession, EquipmentSlots.Stylish,
            "[8068,,,,,,1,1,1,1,0]");
        var outfit = PacketBuilder.EquipmentVisualRefresh(dressed, 0x902u, catalog);
        Check.Equal(DeerHornFashion.LookItemId, Head(outfit), "fashion + horn: the horn overrides the outfit's cap");
        Check.Equal(8062u, ReadUInt32(outfit, 16 + (2 * sizeof(uint))), "fashion + horn: the outfit's other parts stay");
        dressed.FashionHidden = true;
        Check.Equal(HelmetId, Head(PacketBuilder.EquipmentVisualRefresh(dressed, 0x902u, catalog)),
            "fashion + horn, Fashion hidden: the real helmet");

        // The Tool cell resolver: a horn means "no pet look", not an error.
        Check.True(!PetWardrobeLooks.Track(horned) && !PetWardrobeLooks.TryGetOwnerLook(OwnerId, out _),
            "a Deer Horn in the Tool cell gives no pet look");
        var jade = Owner(hornInToolCell: false, hornInBag: false);
        jade.Equipment = EquipmentSlots.SetSlot(jade.Equipment, jade.Profession, EquipmentSlots.Create, "[11161,,,,,,0,1,0,1,0]");
        Check.True(PetWardrobeLooks.Track(jade) && PetWardrobeLooks.TryGetOwnerLook(OwnerId, out var look) && look == 12,
            "a Wardrobe Jade (no horn) still records its pet look");
        Check.Equal(HelmetId, Head(PacketBuilder.EquipmentVisualRefresh(jade, 0x903u, catalog)),
            "a Wardrobe Jade never changes the avatar head");
        Check.True(PetWardrobeLooks.Track(horned), "swapping the jade for a horn clears the pet look");
    }

    private static void CheckToolCellPayloads()
    {
        var horned = Owner(hornInToolCell: true, hornInBag: false);
        var plain = Owner(hornInToolCell: false, hornInBag: false);
        Check.True(DeerHornFashion.IncludeToolCell(horned, null) &&
                   DeerHornFashion.IncludeToolCell(horned, ClientBuildPolicy.StockBuild) &&
                   !DeerHornFashion.IncludeToolCell(plain, ClientBuildPolicy.StockBuild),
            "any client gets the Tool cell while it holds a Deer Horn (so it can be dragged out after a relog)");
        Check.True(!PacketBuilder.EnterMain(horned, DeerHornFashion.IncludeToolCell(horned, null))
                       .SequenceEqual(PacketBuilder.EnterMain(plain, DeerHornFashion.IncludeToolCell(plain, null))),
            "the enter packet carries the horn in the Tool cell");
        Check.True(PacketBuilder.UnsendableItems(horned).Count == 0,
            "the item-entry guard never blanks a Deer Horn in the Tool cell");
        Check.True(PacketBuilder.QuickEquipWornIdentities(horned, DeerHornFashion.IncludeToolCell(horned, ClientBuildPolicy.StockBuild)).Count() ==
                   PacketBuilder.QuickEquipWornIdentities(plain, DeerHornFashion.IncludeToolCell(plain, ClientBuildPolicy.StockBuild)).Count() + 1,
            "a stock client's worn identities name the horn in the Tool cell");
        Check.True(PacketBuilder.PlayerWorldSpawn(horned, 0x55).SequenceEqual(PacketBuilder.PlayerWorldSpawn(plain, 0x55)) &&
                   PacketBuilder.EquipmentItemSnapshot(horned, 0x55u).SequenceEqual(PacketBuilder.EquipmentItemSnapshot(plain, 0x55u)),
            "observer spawn, inspection and bulk snapshots keep showing normal gear (no Tool-cell item)");
    }

    private static void CheckStats()
    {
        var templates = TestItemContent.Content.Templates;
        foreach (var horn in new uint[] { 7000, 7001 })
        {
            Check.True(templates.TryGet(horn, out var template) &&
                       template.EquipmentSlot != EquipmentSlots.Create &&
                       !EquipmentSlots.IsEquipmentKind(template.Kind),
                $"Deer Horn {horn} keeps template slot {template?.EquipmentSlot} and a non-gear kind");
        }
        const string slotJoin = "template.equipment_slot = equipment.slot_index";
        Check.True(PostgresCharacterRuntimeItemProjectionSql.CalculatedStatsForCharacter.Contains(slotJoin) &&
                   PostgresCharacterCombatSecondaryProjectionSql.CommonTableExpressions.Contains(slotJoin),
            "stat projections count an item only in its template slot, so a horn in slot 13 adds no stats");
    }

    private static uint Head(byte[] packet) => ReadUInt32(packet, 16 + (DeerHornFashion.LookIndex * sizeof(uint)));

    private static uint ReadUInt32(byte[] packet, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(offset, 4));

    private static void Install(bool switchOn) =>
        ServerRates.Install(ServerRatesSnapshot.Create([
            KeyValuePair.Create(DeerHornFashion.SwitchKey, switchOn ? 1m : 0m),
            KeyValuePair.Create(PetWardrobeJadePolicy.SwitchKey, 1m),
            KeyValuePair.Create(PetWardrobeJadePolicy.MinimumBuildKey, 4_108_050m)], 1, DateTimeOffset.UtcNow, "check", "test"));

    private static GameCharacter Owner(bool hornInToolCell, bool hornInBag)
    {
        var slots = Enumerable.Repeat("[]", 21).ToArray();
        slots[0] = $"[{HelmetId},24,90,60,250,,10,12,1,1,0]";
        slots[3] = "[2261,13,103,133,33,40,10,12,1,1,0]";
        slots[10] = "[1834,24,90,250,60,230,10,12,1,1,0]";
        if (hornInToolCell)
        {
            slots[EquipmentSlots.Create] = HornEntry;
        }
        var character = new GameCharacter
        {
            Id = OwnerId,
            AccountId = 14,
            Name = "HornOwner",
            Gender = 2,
            Profession = 3,
            Hair = 7,
            Equipment = string.Join('#', slots) + '#',
            KitBag = GameDefaults.EmptyKitBag
        };
        if (hornInBag)
        {
            character.KitBag = KitBagSlots.SetSlot(character.KitBag, 12, HornEntry);
        }
        return character;
    }
}
