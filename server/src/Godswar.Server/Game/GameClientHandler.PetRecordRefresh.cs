using Godswar.Server.Application.Pets;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    /// <summary>
    /// PET-UNBOUND (the admin 26 Nov): redraws a summoned pet whose species, sex
    /// or bound flag changed without touching its level. The stock client
    /// prints "&lt;pet&gt; level up to Lv. N!" for every opcode 10286, so the
    /// Pet Manager's jade, gender and bind results showed a false level-up
    /// line. Instead the companion is recalled, the owned-pet list (10237)
    /// is republished with the new record, and the pet is called out again
    /// (the hatch/unseal order). When the list cannot be rebuilt safely
    /// (pet not summoned, or any pet owner-merged: a rebuild auto-Recalls a
    /// merged pet) the narrow 10286 form is kept. A duplicate replay never
    /// cycles the pet (the "never replay destructive 10237" rule); callers
    /// pass <paramref name="allowCycle"/> only for a committed result.
    /// <paramref name="current"/> must come from <paramref name="pets"/>, so
    /// the owner-merge check over the list covers it too.
    /// </summary>
    private async Task SendPetRecordRefreshAsync(
        PetBootstrapSnapshot current,
        IReadOnlyList<PetBootstrapSnapshot> pets,
        Func<PetBootstrapSnapshot, byte[]> narrowRefresh,
        string reason,
        bool allowCycle,
        CancellationToken cancellationToken)
    {
        var cyclesSummonedModel =
            allowCycle &&
            current.IsCarried && current.IsSummoned &&
            !pets.Any(static pet => pet.ContributesToCharacter);
        if (!cyclesSummonedModel)
        {
            await _session.SendAsync(
                narrowRefresh(current),
                cancellationToken,
                reason + "Refresh");
            return;
        }

        var petId = checked((uint)current.PetId);
        await _session.SendAsync(
            PacketBuilder.PetOperationResult(
                petId,
                PetOperationResultCode.RecallSucceeded),
            cancellationToken,
            reason + "Recall");
        await _session.SendAsync(
            PacketBuilder.OwnedPetList(
                RequirePetContent(),
                pets,
                _characterLoadSnapshot?.PetShed.OpenedCellCount ??
                    PetShedCapacityPolicy.DefaultOpenedCellCount),
            cancellationToken,
            reason + "List");
        await _session.SendAsync(
            PacketBuilder.PetOperationResult(
                petId,
                PetOperationResultCode.CallOutSucceeded),
            cancellationToken,
            reason + "CallOut");
        await _session.SendAsync(
            PacketBuilder.PetWorldPresence(
                petId,
                LocalPlayerObjectId),
            cancellationToken,
            reason + "World");
    }
}
