using Godswar.Server.Application.Commands;
using Godswar.Server.Application.Characters;
using Godswar.Server.Application.Inventory;
using Godswar.Server.Networking.Secure;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private const int DurableKitBagMoveCompactRequestBytes = 20;
    private const int DurableKitBagMoveDetailedRequestBytes = 80;

    private readonly IKitBagItemMoveCommandExecutor?
        _kitBagItemMoveCommands;

    private async Task HandleDurableKitBagItemMoveAsync(
        int sourceKitBagSlot,
        int destinationKitBagSlot,
        Guid clientOperationId,
        CancellationToken cancellationToken)
    {
        if (_account is null || _character is null)
        {
            return;
        }
        if (!TryCaptureCurrentPlayerOwnership(out var ownership))
        {
            RejectLostPlayerOwnership();
            return;
        }

        if (_kitBagItemMoveCommands is null)
        {
            RecordDurableKitBagMoveUnavailable(
                clientOperationId,
                "provider is not configured");
            return;
        }

        var subject = new CommandSubject(
            _account.Id,
            _character.Id);
        KitBagItemMoveExecutionResult execution;
        try
        {
            // A retry after a completed swap sees reversed live slots. Resolve
            // the permanent UUID before capturing either current item state.
            execution = await _kitBagItemMoveCommands.TryReplayAsync(
                subject,
                ownership,
                clientOperationId,
                sourceKitBagSlot,
                destinationKitBagSlot,
                cancellationToken);
            if (!RevalidateCurrentPlayerOwnership(ownership))
            {
                return;
            }

            if (execution.Disposition ==
                KitBagItemMoveExecutionDisposition.ReplayNotFound)
            {
                execution = await ExecuteDurableKitBagItemMoveAsync(
                    subject,
                    sourceKitBagSlot,
                    destinationKitBagSlot,
                    clientOperationId,
                    ownership,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            CommandMetrics.Record(
                CommandFamily.KitBagItemMove,
                CommandIdentityStrength.ClientOperationId,
                CommandOutcome.Cancelled);
            throw;
        }
        catch (PlayerOwnershipValidationException)
        {
            RejectLostPlayerOwnership();
            return;
        }
        catch (Exception ex)
        {
            RecordDurableKitBagMoveUnavailable(
                clientOperationId,
                ex.Message);
            return;
        }

        if (!RevalidateCurrentPlayerOwnership(ownership))
        {
            return;
        }

        if (!execution.IsDurable)
        {
            await HandleNonDurableKitBagMoveOutcomeAsync(
                clientOperationId,
                execution.Disposition,
                ownership,
                cancellationToken);
            return;
        }

        var receipt = execution.Receipt ??
            throw new InvalidDataException(
                "A durable kit-bag move has no receipt.");
        var kitBagBeforeReload = _character!.KitBag ?? string.Empty; // ITEM-STACKS: for the merge's delete acks
        try
        {
            ValidateDurableKitBagMoveReceipt(
                sourceKitBagSlot,
                destinationKitBagSlot,
                receipt);
            await ReloadDurableKitBagMoveProjectionAsync(
                ownership,
                cancellationToken);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            CommandMetrics.Record(
                CommandFamily.KitBagItemMove,
                CommandIdentityStrength.ClientOperationId,
                CommandOutcome.Cancelled);
            throw;
        }
        catch (Exception ex)
        {
            RecordDurableKitBagMoveUnavailable(
                clientOperationId,
                $"projection reload failed: {ex.Message}");
            return;
        }

        if (!RevalidateCurrentPlayerOwnership(ownership))
        {
            return;
        }

        CommandMetrics.Record(
            CommandFamily.KitBagItemMove,
            CommandIdentityStrength.ClientOperationId,
            MapDurableKitBagMoveOutcome(execution.Disposition));
        await SendDurableKitBagMoveReceiptAsync(
            clientOperationId,
            receipt,
            execution.Disposition,
            cancellationToken,
            kitBagBeforeReload);
    }

    private async Task<KitBagItemMoveExecutionResult>
        ExecuteDurableKitBagItemMoveAsync(
            CommandSubject subject,
            int sourceKitBagSlot,
            int destinationKitBagSlot,
            Guid clientOperationId,
            PlayerOwnershipFence ownership,
            CancellationToken cancellationToken,
            bool keepStacksApart = false) // ITEM-STACKS: the bag sort's permutation keeps plain swaps
    {
        var sourceItem = KitBagSlots.GetItem(
            _character!.KitBag,
            sourceKitBagSlot);
        var destinationItem = KitBagSlots.GetItem(
            _character.KitBag,
            destinationKitBagSlot);
        if (!KitBagItemMoveCommandEnvelope.TryCreateCommand(
                clientOperationId,
                sourceKitBagSlot,
                destinationKitBagSlot,
                sourceItem.ToCompactString(),
                destinationItem.ToCompactString(),
                out var command))
        {
            return KitBagItemMoveExecutionResult.InvalidIntent();
        }

        var envelope = KitBagItemMoveCommandEnvelope.Create(
            subject,
            new CommandConnectionCorrelation(
                _commandConnectionId,
                CommandTransportKind.SecureTlsLegacy),
            DateTimeOffset.UtcNow,
            command with { KeepStacksApart = keepStacksApart }) with
        {
            Ownership = ownership
        };
        return await _kitBagItemMoveCommands!.ExecuteAsync(
            envelope,
            cancellationToken);
    }

    private async Task HandleNonDurableKitBagMoveOutcomeAsync(
        Guid clientOperationId,
        KitBagItemMoveExecutionDisposition disposition,
        PlayerOwnershipFence ownership,
        CancellationToken cancellationToken)
    {
        if (disposition ==
            KitBagItemMoveExecutionDisposition.ReplayNotFound)
        {
            RecordDurableKitBagMoveUnavailable(
                clientOperationId,
                "replay remained unresolved");
            return;
        }
        if (disposition is not (
                KitBagItemMoveExecutionDisposition
                    .RequestHashConflict or
                KitBagItemMoveExecutionDisposition.InvalidIntent or
                KitBagItemMoveExecutionDisposition
                    .PreconditionFailed))
        {
            RecordDurableKitBagMoveUnavailable(
                clientOperationId,
                $"unknown execution disposition {disposition}");
            return;
        }

        try
        {
            await ReloadDurableKitBagMoveProjectionAsync(
                ownership,
                cancellationToken);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            CommandMetrics.Record(
                CommandFamily.KitBagItemMove,
                CommandIdentityStrength.ClientOperationId,
                CommandOutcome.Cancelled);
            throw;
        }
        catch (Exception ex)
        {
            RecordDurableKitBagMoveUnavailable(
                clientOperationId,
                $"rejection projection reload failed: {ex.Message}");
            return;
        }

        CommandMetrics.Record(
            CommandFamily.KitBagItemMove,
            CommandIdentityStrength.ClientOperationId,
            MapDurableKitBagMoveOutcome(disposition));
        await SendKitBagRefreshAsync(cancellationToken);
        await SendSecureKitBagMoveResultAsync(
            clientOperationId,
            resultCode: 0,
            disposition ==
                KitBagItemMoveExecutionDisposition
                    .RequestHashConflict
                ? SecureLegacyCommandDisposition.Conflict
                : SecureLegacyCommandDisposition.Rejected,
            inventoryRevision: 0,
            cancellationToken);
    }

    private async Task SendDurableKitBagMoveReceiptAsync(
        Guid clientOperationId,
        KitBagItemMoveExecutionReceipt receipt,
        KitBagItemMoveExecutionDisposition executionDisposition,
        CancellationToken cancellationToken,
        string? kitBagBeforeReload = null)
    {
        var moved = receipt.Status is
            KitBagItemMoveResultStatus.Moved or
            KitBagItemMoveResultStatus.Swapped or
            KitBagItemMoveResultStatus.Stacked;
        // ITEM-STACKS: a full same-item target is stored as a rejection but answered like the legacy move: the
        // client applies retail Bag::Move to the ACK, which leaves both cells as they are. Never on a replay.
        var firstTargetFull =
            executionDisposition == KitBagItemMoveExecutionDisposition.TerminalRejected &&
            receipt.Status == KitBagItemMoveResultStatus.TargetFull;
        if (executionDisposition ==
                KitBagItemMoveExecutionDisposition.Committed &&
            moved ||
            firstTargetFull)
        {
            await _session.SendAsync(
                PacketBuilder.StorageItemKitBagMove(
                    receipt.SourceKitBagSlot,
                    receipt.DestinationKitBagSlot),
                cancellationToken,
                "DurableStorageItemKitBagMoveAck");
        }

        // ITEM-STACKS: the same stackable item on both cells (merged, or kept apart: bound/unbound, full target). The
        // client applies its own retail merge to the move ACK, and detail pages do not evict an icon it already holds,
        // so each changed cell gets the native delete ack before the full bag (the legacy move's stackCase rule).
        if (kitBagBeforeReload is not null && IsDurableStackCase(receipt))
        {
            foreach (var acknowledgement in PacketBuilder.KitBagMutationDeletionAcknowledgements(
                         kitBagBeforeReload,
                         _character!.KitBag ?? string.Empty))
            {
                await _session.SendAsync(acknowledgement, cancellationToken, "DurableStackMergeKitBagDeleteAck");
            }
        }

        // A replayed swap must not receive another non-idempotent move ACK.
        // The full refresh reconciles both slots before the UUID is retired.
        await SendKitBagRefreshAsync(cancellationToken);
        await SendSecureKitBagMoveResultAsync(
            clientOperationId,
            checked((uint)receipt.Status),
            executionDisposition switch
            {
                KitBagItemMoveExecutionDisposition.Committed =>
                    SecureLegacyCommandDisposition.Applied,
                KitBagItemMoveExecutionDisposition.Duplicate =>
                    SecureLegacyCommandDisposition.Replayed,
                _ => SecureLegacyCommandDisposition.Rejected
            },
            receipt.InventoryRevision,
            cancellationToken);
    }

    /// <summary>
    /// ITEM-STACKS: the legacy move's stackCase on the receipt's before states: a merge, or a swap of two cells that
    /// held the same item (bound/unbound pair, full target). For an item that does not stack the extra delete acks are
    /// only a clean repaint of two cells the server rewrote anyway.
    /// </summary>
    internal static bool IsDurableStackCase(KitBagItemMoveExecutionReceipt receipt)
    {
        if (receipt.Status is
                KitBagItemMoveResultStatus.Stacked or
                KitBagItemMoveResultStatus.TargetFull)
        {
            return true;
        }

        if (receipt.Status != KitBagItemMoveResultStatus.Swapped)
        {
            return false;
        }

        var source = CompactItemEntry.Parse(receipt.AuthoritativeSourceCompactItemState);
        var destination = CompactItemEntry.Parse(receipt.AuthoritativeDestinationCompactItemState);
        return !source.IsEmpty && source.Id == destination.Id;
    }

    private async Task RejectUnsupportedDurableKitBagItemMoveAsync(
        Guid clientOperationId,
        CancellationToken cancellationToken)
    {
        if (!_session.IsSecure)
        {
            return;
        }

        CommandMetrics.Record(
            CommandFamily.KitBagItemMove,
            CommandIdentityStrength.ClientOperationId,
            CommandOutcome.InvalidIntent);
        await SendKitBagRefreshAsync(cancellationToken);
        await SendSecureKitBagMoveResultAsync(
            clientOperationId,
            resultCode: 0,
            SecureLegacyCommandDisposition.Rejected,
            inventoryRevision: 0,
            cancellationToken);
    }

    private ValueTask SendSecureKitBagMoveResultAsync(
        Guid clientOperationId,
        uint resultCode,
        SecureLegacyCommandDisposition disposition,
        long inventoryRevision,
        CancellationToken cancellationToken)
    {
        if (!_session.IsSecure)
        {
            throw new InvalidOperationException(
                "Durable kit-bag movement requires secure transport.");
        }

        return _session.SendLegacyCommandResultAsync(
            new SecureLegacyCommandResult(
                disposition,
                (ushort)CommandFamily.KitBagItemMove,
                resultCode,
                checked((ulong)inventoryRevision),
                clientOperationId),
            cancellationToken);
    }

    private async Task ReloadDurableKitBagMoveProjectionAsync(
        PlayerOwnershipFence ownership,
        CancellationToken cancellationToken)
    {
        var accountSnapshot = await _characterSnapshots.ReadAsync(
            _account!.Id,
            _processRealmId,
            cancellationToken);
        if (!RevalidateCurrentPlayerOwnership(ownership))
        {
            throw new InvalidOperationException(
                "The kit-bag owner changed during projection reload.");
        }

        var hydrated =
            CharacterLoadSnapshotHydrator.Hydrate(accountSnapshot);
        if (hydrated is null ||
            hydrated.Character.Id != _character!.Id)
        {
            throw new InvalidDataException(
                "The durable kit-bag move character could not be reloaded.");
        }

        ApplyDurableKitBagMoveProjection(
            _character,
            hydrated.Character);
        _registry.UpdateCharacter(
            _session,
            _character,
            advanceWorldRevision: false);
        _pendingUnequipFollowup = null;
        ClearForgeSelection();
        ClearGearEnhancerSelection();
    }

    internal static void ApplyDurableKitBagMoveProjection(
        GameCharacter liveCharacter,
        GameCharacter persistedCharacter)
    {
        ArgumentNullException.ThrowIfNull(liveCharacter);
        ArgumentNullException.ThrowIfNull(persistedCharacter);
        if (liveCharacter.Id != persistedCharacter.Id ||
            liveCharacter.AccountId != persistedCharacter.AccountId)
        {
            throw new InvalidDataException(
                "A kit-bag move projection cannot change character " +
                "identity.");
        }

        liveCharacter.KitBag = persistedCharacter.KitBag;
    }

    private void ValidateDurableKitBagMoveReceipt(
        int requestedSourceSlot,
        int requestedDestinationSlot,
        KitBagItemMoveExecutionReceipt receipt)
    {
        if (receipt.Family != CommandFamily.KitBagItemMove ||
            receipt.CharacterId != _character!.Id ||
            receipt.SourceKitBagSlot != requestedSourceSlot ||
            receipt.DestinationKitBagSlot != requestedDestinationSlot)
        {
            throw new InvalidDataException(
                "The kit-bag move receipt identity is inconsistent.");
        }
    }

    private void RecordDurableKitBagMoveUnavailable(
        Guid clientOperationId,
        string reason)
    {
        CommandMetrics.Record(
            CommandFamily.KitBagItemMove,
            CommandIdentityStrength.ClientOperationId,
            CommandOutcome.ProviderUnavailable);
        Console.Error.WriteLine(
            "[inventory] durable kit-bag move unresolved; operation " +
            $"remains pending account={_account?.Id} " +
            $"character={_character?.Name ?? "<none>"} " +
            $"operationId={clientOperationId}: {reason}");
    }

    private static CommandOutcome MapDurableKitBagMoveOutcome(
        KitBagItemMoveExecutionDisposition disposition) =>
        disposition switch
        {
            KitBagItemMoveExecutionDisposition.Committed =>
                CommandOutcome.Accepted,
            KitBagItemMoveExecutionDisposition.Duplicate =>
                CommandOutcome.Duplicate,
            KitBagItemMoveExecutionDisposition.RequestHashConflict =>
                CommandOutcome.RequestHashConflict,
            KitBagItemMoveExecutionDisposition.InvalidIntent =>
                CommandOutcome.InvalidIntent,
            KitBagItemMoveExecutionDisposition.TerminalRejected or
                KitBagItemMoveExecutionDisposition
                    .PreconditionFailed or
                KitBagItemMoveExecutionDisposition.ReplayNotFound =>
                    CommandOutcome.PreconditionFailed,
            _ => CommandOutcome.ProviderUnavailable
        };
}
