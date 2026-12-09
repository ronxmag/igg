using System.Collections.Concurrent;
using Godswar.Server.Application.Pets;

namespace Godswar.Server.State;

/// <summary>
/// WARDROBE-JADES: the one resolver for a pet's drawn species. While its owner has a Wardrobe Jade in the Tool cell
/// (equipment slot 13) and <c>pet.wardrobe_jades</c> is on, the owner's carried pet (the one that is called out) is
/// drawn as the jade's species. Only the three client species bytes use it: owned-pet record 10237 +0x24, world
/// presence 10248 +12 and level/bind refresh 10286 +68. Everything else (food kind 10237 +0x26, skill rules, merges,
/// species checks, the database) keeps the real <see cref="PetBootstrapSnapshot.SpeciesId"/>.
/// </summary>
/// <remarks>
/// <para>Keyed by owner character id and fed from the authoritative online character: every install of the
/// session's character (login, store reloads after equip and unequip), every world join and character update in
/// the session registry; a character switch forgets the previous one. An offline owner's stale entry is harmless
/// (no pet of an offline owner is drawn) and is replaced at the next login. Packet builders are static, so the
/// resolver is too.</para>
/// <para>The carried pet (not only the summoned one) borrows the look so its owned-list record already carries
/// it when the client calls it out; the pet window portrait and "Type" line show the look too (rig, 28 Nov).</para>
/// </remarks>
internal static class PetWardrobeLooks
{
    private static readonly ConcurrentDictionary<int, short> LookByOwner = new();

    /// <summary>
    /// Records (or clears) the look from the character's Tool cell. Returns true when it changed. Any other item there
    /// (DEER-HORN-FASHION: a Deer Horn) or an empty cell means "no pet look", never an error.
    /// </summary>
    public static bool Track(GameCharacter? character)
    {
        if (character is null || character.Id <= 0)
        {
            return false;
        }
        var itemId = EquipmentSlots.GetItemId(character.Equipment, character.Profession, EquipmentSlots.Create);
        if (PetWardrobeJadeCatalog.TryGetLookSpecies(itemId, out var look))
        {
            var previous = LookByOwner.TryGetValue(character.Id, out var old) ? old : (short)0;
            LookByOwner[character.Id] = look;
            return previous != look;
        }
        return LookByOwner.TryRemove(character.Id, out _);
    }

    public static void Forget(int characterId) => LookByOwner.TryRemove(characterId, out _);

    /// <summary>The Tool-cell look of an online owner, ignoring the switch (diagnostics and checks).</summary>
    public static bool TryGetOwnerLook(int ownerCharacterId, out short speciesId) =>
        LookByOwner.TryGetValue(ownerCharacterId, out speciesId);

    /// <summary>Whether this pet is drawn with a borrowed look right now.</summary>
    public static bool TryGetLook(PetBootstrapSnapshot pet, out short speciesId)
    {
        speciesId = 0;
        if (pet is null ||
            !pet.IsCarried ||
            pet.ContributesToCharacter ||
            !string.Equals(pet.ActivityState, "owned", StringComparison.Ordinal) ||
            !LookByOwner.TryGetValue(pet.OwnerCharacterId, out var look) ||
            look == pet.SpeciesId ||
            !PetWardrobeJadePolicy.IsEnabled)
        {
            return false;
        }
        speciesId = look;
        return true;
    }

    /// <summary>The species byte the client draws: the borrowed look, else the real species.</summary>
    public static byte DisplaySpecies(PetBootstrapSnapshot pet) =>
        TryGetLook(pet, out var look) ? checked((byte)look) : checked((byte)pet.SpeciesId);

    internal static void ClearForChecks() => LookByOwner.Clear();
}
