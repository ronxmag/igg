using Godswar.Server.Application.Rates;
using Godswar.Server.State;

namespace Godswar.Server.Application.Items;

/// <summary>
/// DEER-HORN-FASHION (the admin, 5 Dec 2026): the Christmas Deer Horn (7000/7001, client type "create", published as a
/// consume item) worn in the bag window's Fashion-tab Tool cell (equipment slot 13) draws the reindeer head item 9000
/// (client models male_cap_9000 / female_cap_9000) at avatar index 0 of the 0x27D9 look packet.
/// </summary>
/// <remarks>
/// <para>Look only: the real helmet stays equipped and keeps its stats, and the horn adds none (its template slot is 0,
/// so the stat projections, which join <c>template.equipment_slot = slot_index</c>, never count it in slot 13).</para>
/// <para>Hot switch <c>item.deer_horn_fashion</c> (default 0): 0 refuses new horns in the Tool cell and stops drawing
/// the look at the next redraw; taking a horn out always works. The Owl (7002/7003) stays refused. Every client has
/// the 7000/7001 items, so unlike Wardrobe Jades there is no client build gate. One Tool cell: a player wears the Deer
/// Horn or a Wardrobe Jade pet look, not both.</para>
/// </remarks>
internal static class DeerHornFashion
{
    public const string SwitchKey = "item.deer_horn_fashion";
    public const uint DeerHornItemId = 7000;
    public const uint DeerHornAltItemId = 7001;
    public const uint LookItemId = 9000; // head item: reindeer head with antlers
    public const int LookIndex = EquipmentSlots.Head; // 0x27D9 avatar index 0

    public static bool IsDeerHorn(uint itemId) => itemId is DeerHornItemId or DeerHornAltItemId;

    public static bool IsEnabled => ServerRates.Current.Absolute(SwitchKey) == 1m;

    /// <summary>Whether a Deer Horn sits in the character's Tool cell (switch ignored).</summary>
    public static bool IsWorn(GameCharacter? character) =>
        character is not null &&
        IsDeerHorn(EquipmentSlots.GetItemId(character.Equipment, character.Profession, EquipmentSlots.Create));

    /// <summary>
    /// Whether the avatar is drawn with the reindeer head now: horn worn and switch on, unless a fashion item is worn
    /// with Show unticked. With no fashion item the Show box is ignored: the stock client sends Show unticked at every
    /// login and after a fashion item comes off, and cannot tick it again without one.
    /// </summary>
    public static bool ShowsLook(GameCharacter? character) =>
        character is not null &&
        IsWorn(character) &&
        IsEnabled &&
        !(character.FashionHidden &&
          !EquipmentSlots.GetItem(character.Equipment, character.Profession, EquipmentSlots.Stylish).IsEmpty);

    /// <summary>
    /// Whether this session's enter packet and worn quick-equip identities may carry the Tool cell: a client that can
    /// show Wardrobe Jades, or any client while the cell holds a Deer Horn (every client has 7000/7001), so the horn
    /// is visible in the cell and can be dragged out after a relog.
    /// </summary>
    public static bool IncludeToolCell(GameCharacter? character, uint? clientBuild) =>
        Godswar.Server.Application.Pets.PetWardrobeJadePolicy.ClientCanShow(clientBuild) || IsWorn(character);

    // Literal texts: editor/data/rate_text.json carries the same words (tests/test_help_text_unit.py).
    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(SwitchKey, "Items and NPC features", "Deer Horn as fashion (Tool cell)", "on/off", ServerRateKind.Absolute,
            0m, 0m, 1m, 1m, 98, "Application/Items/DeerHornFashion.cs",
            "1 = a Christmas Deer Horn (7000/7001) in the bag's Fashion-tab Tool cell draws the reindeer head on " +
            "the character for everyone (a worn fashion item's Show box hides it). Look only: the real helmet and its stats stay; the " +
            "horn adds no stats. 0 = no new horns in the Tool cell and no reindeer head (taking one out still " +
            "works). One Tool cell: a Wardrobe Jade or a Deer Horn, not both. Takes effect at the next redraw.")
    ];
}
