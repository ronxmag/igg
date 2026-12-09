namespace Godswar.Server.State;

/// <summary>
/// WARDROBE-JADES (the admin, console bt2 o1, 28 Nov 2026): one Wardrobe Jade per pet species. It sits in the bag
/// window's Fashion-tab Tool cell (equipment slot 13, client item type <c>create</c>). While one is equipped, the
/// owner's carried pet is drawn as that species; its real species, stats, skills, merges and food stay.
/// </summary>
/// <remarks>
/// <para>Ids 11150-11194 = species 1-45 (Magic Jades 11050-11094 + 100). Free in the 1.5.13 client
/// (every Settings/Sys/*.xml), in every server baseline and on live (item_templates, published definitions and
/// character_items checked read-only on 28 Nov 2026). Bloodfang (species 46, Magic Jade 11096) is not covered.</para>
/// <para>Pure arithmetic on purpose: the look resolver runs inside packet builders and must not depend on a
/// catalog instance. The published item templates (PetWardrobeJadeItemContentBaseline) carry the same ids.</para>
/// </remarks>
internal static class PetWardrobeJadeCatalog
{
    public const uint FirstItemId = 11150;
    public const int SpeciesCount = 45; // = the stock species count (WardrobeJadeChecks asserts it)
    public const uint LastItemId = FirstItemId + SpeciesCount - 1;
    public const string ItemKind = "create";
    public const string NamePrefix = "Wardrobe Jade: ";

    public static bool IsWardrobeJade(uint itemId) => itemId is >= FirstItemId and <= LastItemId;

    /// <summary>The look species (1-45) a Wardrobe Jade gives, or false when the id is not one.</summary>
    public static bool TryGetLookSpecies(uint itemId, out short speciesId)
    {
        if (!IsWardrobeJade(itemId))
        {
            speciesId = 0;
            return false;
        }
        speciesId = checked((short)(itemId - FirstItemId + 1));
        return true;
    }

    public static uint ItemIdFor(short speciesId) =>
        speciesId is >= 1 and <= SpeciesCount
            ? FirstItemId + (uint)(speciesId - 1)
            : throw new ArgumentOutOfRangeException(nameof(speciesId), speciesId, "Species 1-45 only.");

    /// <summary>The Wardrobe Jade a stock Magic Jade (11050-11094) trades into, 1:1 at the Pet Manager.</summary>
    public static bool TryGetForMagicJade(uint magicJadeItemId, out uint wardrobeJadeItemId)
    {
        if (magicJadeItemId is >= 11050 and <= 11094)
        {
            wardrobeJadeItemId = magicJadeItemId + (FirstItemId - 11050);
            return true;
        }
        wardrobeJadeItemId = 0;
        return false;
    }
}
