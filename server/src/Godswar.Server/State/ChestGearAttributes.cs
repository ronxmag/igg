using Godswar.Server.Application.World.Content;

namespace Godswar.Server.State;

/// <summary>
/// CHEST-GEAR (the admin 26 Nov: "gear should have good stats - 3 or 4 stats"). Gear from an Iron Box or a Minoan Chest
/// rolls its bonus attributes with the drop roller (<see cref="LootRollContent"/>): the item's own
/// <c>item_allowed_attributes</c> list, one attribute per stat type, slot 5 left for an Attribute Stone, levels NULL,
/// quality and grade from a <c>loot_roll_profiles</c> row named per box below. The pool is narrowed to the stat types
/// that help the opener's class. No profile row (or the hot switch at 0) = the plain Q1/G1 item, as before.
/// Profile numbers live in the data step (Development/chest-gear-2026-11-26/sql), not here.
/// </summary>
internal static class ChestGearAttributes
{
    public const string RateKey = "box.chest_gear_attributes";

    /// <summary>Stat types kept after the class filter must be at least this many, or the whole pool is used.</summary>
    public const int MinimumStatTypes = 4;

    private static readonly IReadOnlyDictionary<uint, string> Profiles = new Dictionary<uint, string>
    {
        [4400] = "chest_iron_lv001", [4401] = "chest_iron_lv050", [4402] = "chest_iron_lv080",
        [4403] = "chest_iron_lv100", [4404] = "chest_iron_lv050",
        [4405] = "chest_minoan_lv001", [4406] = "chest_minoan_lv050", [4407] = "chest_minoan_lv080",
        [4408] = "chest_minoan_lv100", [4409] = "chest_minoan_lv050",
        // Lead 26 Nov: Pandora Boxes too, at the Minoan levels of the same tier.
        [4410] = "chest_pandora_lv001", [4411] = "chest_pandora_lv050", [4412] = "chest_pandora_lv080",
        [4413] = "chest_pandora_lv100", [4414] = "chest_pandora_lv050",
    };

    public static IReadOnlyDictionary<uint, string> ProfileByBox => Profiles;

    public static bool IsEnabled => Application.Rates.ServerRates.Current.Get(RateKey) >= 1m;

    // BOXES-TIER: with the tier contents on, the top boxes (Class Suit III-IV gear) roll with the Lv140+ profiles.
    private static readonly IReadOnlyDictionary<uint, string> TopTierProfiles = new Dictionary<uint, string>
    {
        [4404] = "chest_iron_lv140", [4409] = "chest_minoan_lv140", [4414] = "chest_pandora_lv140",
    };

    public static bool TryGetProfileKey(uint boxId, out string profileKey) =>
        GiftPackPolicy.BoxTiersEnabled && TopTierProfiles.TryGetValue(boxId, out profileKey!) ||
        Profiles.TryGetValue(boxId, out profileKey!);

    // Stat types (item_attribute_templates.stat_type): 0 physical attack, 2 magic attack, 8 physical damage %,
    // 9 magic damage %, 18 healing done %, 19 ignore physical defence %, 20 ignore magic defence %.
    // Warrior and Champion fight with physical attacks; Priest and Mage with magic; only the Priest heals.
    private static readonly short[] NotForPhysical = [2, 9, 18, 20];
    private static readonly short[] NotForPriest = [0, 8, 19];
    private static readonly short[] NotForMage = [0, 8, 18, 19];

    /// <summary>Profession 0 Warrior, 1 Champion, 2 Priest, 3 Mage (anything else keeps the whole pool).</summary>
    public static bool SuitsClass(int profession, short statType) => profession switch
    {
        0 or 1 => !NotForPhysical.Contains(statType),
        2 => !NotForPriest.Contains(statType),
        3 => !NotForMage.Contains(statType),
        _ => true,
    };
}
