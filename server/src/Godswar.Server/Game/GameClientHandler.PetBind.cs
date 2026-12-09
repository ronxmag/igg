using Godswar.Server.Application.Commands;
using Godswar.Server.Application.Pets;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private async Task<PetDurableReceipt?> HandleDurablePetBindAsync(
        PetCommandOperationIdentity identity,
        CancellationToken cancellationToken)
    {
        if (!TryCreatePetSubject(identity, out var subject) ||
            _petDurableCommands is null)
        {
            RecordPetProviderUnavailable(
                CommandFamily.PetBind,
                identity,
                "provider or active character is unavailable");
            return null;
        }

        var correlation = PetCorrelation(identity);
        var command = new PetBindCommand(identity);
        var unownedEnvelope = identity.IsSecureClient
            ? PetBindCommandEnvelope.Create(
                subject,
                correlation,
                DateTimeOffset.UtcNow,
                command)
            : PetBindCommandEnvelope.CreateRawLocal(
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
            CommandFamily.PetBind,
            ownership,
            () => _petDurableCommands.ExecuteAsync(
                envelope,
                cancellationToken),
            cancellationToken);
    }

    private async Task<bool> SendPetBindProjectionAsync(
        PetDurableReceipt receipt,
        PetDurableExecutionDisposition disposition,
        IReadOnlyList<PetBootstrapSnapshot> pets,
        CancellationToken cancellationToken)
    {
        if (receipt.Status ==
            PetDurableReceiptStatus.PetBindPetNotSummoned)
        {
            return true;
        }

        var current = pets.SingleOrDefault(
            pet => pet.PetId == receipt.PetId);
        if (disposition == PetDurableExecutionDisposition.Committed &&
            (current is null || !current.IsBound ||
             current.Revision != receipt.PetRevision))
        {
            return false;
        }
        if (current is null)
        {
            return true;
        }

        if (!receipt.Succeeded)
        {
            // PET-UNBOUND: a refused bind changed nothing; the client already
            // holds this state, and a 10286 would print a false level-up line.
            return true;
        }

        // PET-UNBOUND: no 10286 while summoned (false level-up line).
        await SendPetRecordRefreshAsync(
            current,
            pets,
            pet => PacketBuilder.PetAppearanceRefresh(
                RequirePetContent(),
                pet),
            "DurablePetBind",
            disposition == PetDurableExecutionDisposition.Committed,
            cancellationToken);
        return true;
    }
}
