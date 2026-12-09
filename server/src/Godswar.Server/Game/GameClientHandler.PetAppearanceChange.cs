using Godswar.Server.Application.Commands;
using Godswar.Server.Application.Pets;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private async Task<PetDurableReceipt?>
        HandleDurablePetAppearanceChangeAsync(
        PetCommandOperationIdentity identity,
        int kitBagSlot,
        CancellationToken cancellationToken)
    {
        if (!TryCreatePetSubject(identity, out var subject) ||
            _petDurableCommands is null)
        {
            RecordPetProviderUnavailable(
                CommandFamily.PetAppearanceChange,
                identity,
                "provider or active character is unavailable");
            return null;
        }

        var correlation = PetCorrelation(identity);
        var command = new PetAppearanceChangeCommand(identity, kitBagSlot);
        var unownedEnvelope = identity.IsSecureClient
            ? PetAppearanceChangeCommandEnvelope.Create(
                subject,
                correlation,
                DateTimeOffset.UtcNow,
                command)
            : PetAppearanceChangeCommandEnvelope.CreateRawLocal(
                subject,
                correlation,
                DateTimeOffset.UtcNow,
                command);
        if (!TryBindCurrentPlayerOwnership(
                unownedEnvelope,
                out var envelope,
                out var ownership))
        {
            return null;
        }

        return await ExecuteAndCompletePetCommandAsync(
            identity,
            CommandFamily.PetAppearanceChange,
            ownership,
            () => _petDurableCommands.ExecuteAsync(
                envelope,
                cancellationToken),
            cancellationToken);
    }

    private async Task<bool> SendPetAppearanceChangeProjectionAsync(
        PetDurableReceipt receipt,
        PetDurableExecutionDisposition disposition,
        IReadOnlyList<PetBootstrapSnapshot> pets,
        string previousKitBag,
        CancellationToken cancellationToken)
    {
        if (!receipt.Succeeded)
        {
            return true;
        }
        if (_character is null)
        {
            return false;
        }

        var current = pets.SingleOrDefault(pet => pet.PetId == receipt.PetId);
        if (disposition == PetDurableExecutionDisposition.Committed &&
            (current is null ||
             current.Revision != receipt.PetRevision ||
             receipt.AppearanceChange is not { IsValid: true } evidence ||
             current.SpeciesId != evidence.NewSpeciesId))
        {
            return false;
        }

        if (disposition == PetDurableExecutionDisposition.Committed)
        {
            foreach (var deletion in
                     PacketBuilder.KitBagMutationDeletionAcknowledgements(
                         previousKitBag,
                         _character.KitBag))
            {
                await _session.SendAsync(
                    deletion,
                    cancellationToken,
                    "DurablePetAppearanceBagMutationClear");
            }
            await SendKitBagRefreshAsync(cancellationToken);
        }

        // A retry is reconciled from the current state of the receipt pet,
        // never from historical evidence and never from whichever pet may
        // have been summoned since the original request.
        if (current is null)
        {
            return true;
        }

        // PET-UNBOUND: Recall, 10237 list, Call Out, world presence while
        // summoned (no 10286, which printed a false level-up line); 10286
        // only when the pet is not summoned or a pet is owner-merged.
        await SendPetRecordRefreshAsync(
            current,
            pets,
            pet => PacketBuilder.PetAppearanceRefresh(
                RequirePetContent(),
                pet),
            "DurablePetAppearance",
            disposition == PetDurableExecutionDisposition.Committed,
            cancellationToken);
        return true;
    }
}
