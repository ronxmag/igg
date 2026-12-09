using Godswar.Server.Application.Pets;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.Game;

/// <summary>
/// WARDROBE-JADES (the admin, console bt2 o1): the live redraw after the Tool cell changes. The owner's client draws its
/// summoned pet from the owned-pet record (10237), so the pet is recalled, the list is republished with the
/// borrowed (or real) species and the pet is called out again (SendPetRecordRefreshAsync, the hatch/unseal order).
/// The recall/call-out cycle and the owner's equipment broadcast drop the companion from players who already see
/// the owner, so the world presence (10248, species from <see cref="PetWardrobeLooks"/>) is sent to them again,
/// the pet-swap way (rig 28 Nov: without it an observer loses sight of the pet until it re-enters view).
/// </summary>
internal sealed partial class GameClientHandler
{
    private bool WardrobeJadesSupportedByClient => PetWardrobeJadePolicy.ClientSupports(_clientBuild);

    private async Task RefreshWardrobeLookAsync(
        string reason,
        CancellationToken cancellationToken,
        IReadOnlyList<PetBootstrapSnapshot>? currentPets = null)
    {
        if (_character is null)
        {
            return;
        }
        PetWardrobeLooks.Track(_character);
        var pets = currentPets ?? _characterLoadSnapshot?.Pets ?? [];
        var carried = pets.SingleOrDefault(static pet => pet.IsCarried && !pet.ContributesToCharacter);
        var look = PetWardrobeLooks.TryGetOwnerLook(_character.Id, out var owned) ? owned : (short)0;
        Console.WriteLine(
            $"[wardrobe] redraw reason={reason} character={_character.Name} toolCellLook={look} " +
            $"pet={carried?.PetId ?? 0} species={carried?.SpeciesId ?? 0} " +
            $"drawn={(carried is null ? 0 : PetWardrobeLooks.DisplaySpecies(carried))} " +
            $"switch={(PetWardrobeJadePolicy.IsEnabled ? 1 : 0)}");
        if (carried is null)
        {
            return;
        }
        if (!carried.IsSummoned)
        {
            // Nothing is drawn: a silent list rebuild is enough (no summoned pet to recall).
            if (!pets.Any(static pet => pet.IsSummoned || pet.ContributesToCharacter))
            {
                await PublishOwnedPetUtilityListAsync(pets, cancellationToken, "WardrobeLookList");
            }
            return;
        }

        await SendPetRecordRefreshAsync(
            carried,
            pets,
            pet => PacketBuilder.PetAppearanceRefresh(RequirePetContent(), pet),
            "WardrobeLook",
            allowCycle: true,
            cancellationToken);
        if (!_registry.IsPetOwnerMergePresentationActive(_session))
        {
            await _registry.BroadcastToCurrentWorldInstanceAsync(
                _session,
                PacketBuilder.PetWorldPresence(carried, CurrentPlayerObjectId),
                cancellationToken,
                includeRoutingSession: false,
                label: "WardrobeLookWorldPresence");
        }
    }
}
