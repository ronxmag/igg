using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Godswar.Server.Application.Commands;
using Godswar.Server.Application.Talents;
using Godswar.Server.Networking;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private async Task HandleStorageItemAsync(GamePacket packet, CancellationToken cancellationToken)
    {
        LogInventoryPacket(packet);

        if (_account is null || _character is null)
        {
            Console.WriteLine("[equip-re] StorageItem ignored: no active character");
            return;
        }

        if (TryReadStorageItemEquipmentBagTransfer(packet.Payload, out var equipmentSlot, out var bagSlot))
        {
            // BAGS-RETAIL: a bag cell on a locked page is always empty, so it can only be an unequip target.
            if (!KitBagCapacity.IsOpen(bagSlot, _character.BagPages))
            {
                Console.WriteLine($"[bags] unequip refused: character={_character.Name} cell={bagSlot} is on a locked bag page (pages={_character.BagPages})");
                if (packet.ClientOperationId is { } lockedTransferId && _session.IsSecure)
                {
                    await RejectUnsupportedDurableEquipmentBagTransferAsync(equipmentSlot, bagSlot, lockedTransferId, cancellationToken);
                }
                else
                {
                    await SendEquipmentBagTransferRejectionRefreshAsync(equipmentSlot, bagSlot, cancellationToken);
                }
                return;
            }

            if (packet.ClientOperationId is { } transferOperationId)
            {
                if (_session.IsSecure &&
                    packet.Length ==
                        DurableEquipmentBagTransferRequestBytes)
                {
                    await HandleDurableEquipmentBagTransferAsync(
                        equipmentSlot,
                        bagSlot,
                        transferOperationId,
                        cancellationToken);
                    return;
                }

                await RejectUnsupportedDurableEquipmentBagTransferAsync(
                    equipmentSlot,
                    bagSlot,
                    transferOperationId,
                    cancellationToken);
                return;
            }

            CommandMetrics.RecordUnsupportedLegacyIdentity(
                CommandFamily.EquipmentBagTransfer);
            if (_session.IsSecure)
            {
                // The secure native shim assigns an operation ID to every
                // supported stock opcode-10052 shape. A tokenless request on
                // that transport is therefore an identity downgrade around
                // the permanent family-15 inbox. Raw legacy TCP retains its
                // compatibility path until that transport is retired.
                await SendEquipmentBagTransferRejectionRefreshAsync(
                    equipmentSlot,
                    bagSlot,
                    cancellationToken);
                return;
            }

            // ROUND3: denial disconnects; return before action inference or any follow-up identity refresh.
            if (!AllowLegacyPlayerMutationFallback("equipment_bag_transfer"))
            {
                return;
            }

            await HandleEquipmentBagTransferAsync(equipmentSlot, bagSlot, cancellationToken);
            await SendQuickEquipWornIdentitiesAsync(cancellationToken);
            return;
        }

        if (TryReadStorageItemDelete(packet.Payload, out var deletedSlot))
        {
            if (packet.ClientOperationId is { } clientOperationId)
            {
                if (_session.IsSecure &&
                    packet.Length == DurableKitBagDeleteRequestBytes)
                {
                    await HandleDurableKitBagItemDeleteAsync(
                        deletedSlot,
                        clientOperationId,
                        cancellationToken);
                    return;
                }

                await RejectUnsupportedDurableKitBagItemDeleteAsync(
                    clientOperationId,
                    cancellationToken);
                return;
            }

            CommandMetrics.RecordUnsupportedLegacyIdentity(
                CommandFamily.KitBagItemDelete);
            if (_session.IsSecure)
            {
                await SendKitBagRefreshAsync(cancellationToken);
                return;
            }

            await HandleDeleteKitBagItemAsync(deletedSlot, cancellationToken);
            return;
        }

        if (TryReadStorageItemKitBagMove(packet.Payload, out var moveSourceSlot, out var moveDestinationSlot))
        {
            // BAGS-RETAIL: nothing moves onto a locked bag page (the source there is always empty).
            if (!KitBagCapacity.IsOpen(moveDestinationSlot, _character.BagPages) ||
                !KitBagCapacity.IsOpen(moveSourceSlot, _character.BagPages))
            {
                Console.WriteLine($"[bags] move refused: character={_character.Name} {moveSourceSlot}->{moveDestinationSlot} touches a locked bag page (pages={_character.BagPages})");
                if (packet.ClientOperationId is { } lockedMoveId && _session.IsSecure)
                {
                    await RejectUnsupportedDurableKitBagItemMoveAsync(lockedMoveId, cancellationToken);
                }
                else
                {
                    await SendKitBagRefreshAsync(cancellationToken);
                }
                return;
            }

            if (packet.ClientOperationId is { } moveOperationId)
            {
                if (_session.IsSecure &&
                    packet.Length is
                        DurableKitBagMoveCompactRequestBytes or
                        DurableKitBagMoveDetailedRequestBytes &&
                    moveSourceSlot != moveDestinationSlot)
                {
                    await HandleDurableKitBagItemMoveAsync(
                        moveSourceSlot,
                        moveDestinationSlot,
                        moveOperationId,
                        cancellationToken);
                    return;
                }

                await RejectUnsupportedDurableKitBagItemMoveAsync(
                    moveOperationId,
                    cancellationToken);
                return;
            }

            CommandMetrics.RecordUnsupportedLegacyIdentity(
                CommandFamily.KitBagItemMove);
            if (_session.IsSecure)
            {
                await SendKitBagRefreshAsync(cancellationToken);
                return;
            }

            await HandleMoveKitBagItemAsync(moveSourceSlot, moveDestinationSlot, cancellationToken);
            return;
        }

        Console.WriteLine("[equip-re] StorageItem ignored: payload does not match known equip/unequip shapes");
    }

    private async Task HandleCompatibilityTalentUpgradeAsync(
        LegacyTalentUpgradeCommandAdapter.AdaptedCommand adapted,
        DateTimeOffset receivedAt,
        CancellationToken cancellationToken)
    {
        if (!AllowLegacyPlayerMutationFallback(
                "talent_upgrade"))
        {
            return;
        }

        var envelope = adapted.Envelope;
        var attempt = _registry.CommandAttempts.TryBegin(
            envelope.OperationId,
            envelope.RequestHash,
            receivedAt);
        if (attempt != CommandAttemptDecision.Accepted)
        {
            var outcome =
                attempt == CommandAttemptDecision.RequestHashConflict
                    ? CommandOutcome.RequestHashConflict
                    : CommandOutcome.Duplicate;
            CommandMetrics.Record(
                envelope.Family,
                envelope.IdentityStrength,
                outcome);
            return;
        }

        TalentUpgradeResult? result;
        try
        {
            LegacyPersistenceMetrics.Record(
                LegacyPersistenceOperation.UpgradeTalent);
            result = await _store.UpgradeTalentAsync(
                envelope.Subject.AccountId,
                envelope.Subject.CharacterId,
                envelope.Command.TalentId,
                envelope.Command.ExpectedRank,
                adapted.ClientTalentPoints,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            ReleaseCompatibilityAttempt(envelope);
            CommandMetrics.Record(
                envelope.Family,
                envelope.IdentityStrength,
                CommandOutcome.Cancelled);
            throw;
        }
        catch
        {
            ReleaseCompatibilityAttempt(envelope);
            CommandMetrics.Record(
                envelope.Family,
                envelope.IdentityStrength,
                CommandOutcome.ProviderUnavailable);
            throw;
        }

        if (result is null)
        {
            ReleaseCompatibilityAttempt(envelope);
            CommandMetrics.Record(
                envelope.Family,
                envelope.IdentityStrength,
                CommandOutcome.PreconditionFailed);
            return;
        }

        _registry.CommandAttempts.Complete(
            envelope.OperationId,
            envelope.RequestHash,
            DateTimeOffset.UtcNow);
        CommandMetrics.Record(
            envelope.Family,
            envelope.IdentityStrength,
            CommandOutcome.Accepted);
        InstallUpdatedCharacter(result.Character);
        await RefreshActiveCharacterStatsAsync(
            "talent-upgrade",
            cancellationToken);
        _registry.UpdateCharacter(_session, _character!);
        await _session.SendAsync(
            BuildLocalPlayerStatusUpdate(),
            cancellationToken,
            "PlayerStatusUpdate");
        await _session.SendAsync(
            PacketBuilder.TalentUpgradeAck(result),
            cancellationToken,
            "TalentUpgradeAck");
    }

    private void ReleaseCompatibilityAttempt(
        CommandEnvelope<TalentUpgradeCommand> envelope)
    {
        _registry.CommandAttempts.Release(
            envelope.OperationId,
            envelope.RequestHash);
    }

    private async Task HandleBagItemActionAsync(GamePacket packet, CancellationToken cancellationToken)
    {
        LogInventoryPacket(packet);
        // The raw frame goes to the readable trace file as well: the console
        // boundary folds these diagnostics into counters, and this opcode is the
        // one that decides whether a picked-up item is written at all.
        MonsterLootTrace.Log(
            $"10056-raw character={_character?.Name} len={packet.Buffer.Length} " +
            $"hex={Convert.ToHexString(packet.Buffer)}");

        if (_account is null || _character is null)
        {
            Console.WriteLine("[equip-re] BagItemAction ignored: no active character");
            return;
        }

        if (await TryHandleQuickEquipStepAsync(packet, cancellationToken))
        {
            return;
        }

        if (await TryHandleGroundLootPickupAsync(packet, cancellationToken))
        {
            return;
        }

        // A quest reward item arrives in the same 40-byte shape with no ground
        // item behind it, so it is offered the chance to be paid before the
        // request is read as a move.
        if (await TryHandleQuestRewardItemGrantAsync(packet, cancellationToken))
        {
            return;
        }

        if (await TryAnswerQuickEquipIdentityAsync(packet, cancellationToken))
        {
            return;
        }

        if (!TryReadBagItemAction(packet.Payload, out var sourceSlot, out var itemId))
        {
            Console.WriteLine("[equip-re] BagItemAction ignored: payload does not match captured bag-to-equipment shape");
            return;
        }

        if (TryConsumeUnequipFollowup(sourceSlot, itemId))
        {
            Console.WriteLine(
                $"[equip-re] BagItemAction unequip follow-up acknowledged character={_character.Name} sourceSlot={sourceSlot} item={itemId}");
            await _session.SendAsync(
                PacketBuilder.BagItemActionAck(packet.Buffer),
                cancellationToken,
                "BagItemActionAck");
            return;
        }

        Console.WriteLine(
            MatchesCurrentKitBagItem(_character, sourceSlot, itemId)
                ? $"[equip-re] BagItemAction acknowledged character={_character.Name} sourceSlot={sourceSlot} item={itemId}"
                : $"[equip-re] BagItemAction acknowledged without matching authoritative item sourceSlot={sourceSlot} item={itemId}");

        await _session.SendAsync(
            PacketBuilder.BagItemActionAck(packet.Buffer),
            cancellationToken,
            "BagItemActionInspectAck");
    }

    /// <summary>
    /// Opcode 10114 is how the installed client announces the item it just put
    /// into its bag - a corpse pickup and a quest reward both arrive this way -
    /// and it is the only thing it sends for a pickup: the 40-byte 10056
    /// descriptor only follows as its echo of the bag records this server pushes
    /// back. So the announcement is offered the two writes it can mean before it
    /// is read as a plain inspection.
    /// </summary>
    private async Task HandleItemInfoRequestAsync(
        GamePacket packet,
        CancellationToken cancellationToken)
    {
        LogInventoryPacket(packet);

        if (_account is null || _character is null ||
            !TryReadItemInfoRequest(
                packet.Payload,
                out var sourceSlot,
                out var itemId))
        {
            Console.WriteLine(
                "[equip-re] ItemInfoRequest ignored: payload does not match the authoritative kitbag item");
            return;
        }

        if (await TryHandleQuestRewardItemGrantAsync(
                packet,
                sourceSlot,
                itemId,
                cancellationToken))
        {
            return;
        }

        if (await TryHandleAnnouncedGroundPickupAsync(
                sourceSlot,
                itemId,
                cancellationToken))
        {
            return;
        }

        Console.WriteLine(
            MatchesCurrentKitBagItem(_character, sourceSlot, itemId)
                ? $"[equip-re] ItemInfoRequest sourceSlot={sourceSlot} item={itemId}"
                : "[equip-re] ItemInfoRequest ignored: payload does not match the authoritative kitbag item");
    }

    private async Task HandleUnequipItemAsync(int equipmentSlot, int destinationSlot, CancellationToken cancellationToken)
    {
        if (!EquipmentSlots.IsEquipmentSlot(equipmentSlot) || destinationSlot is < 0 or >= 96)
        {
            Console.WriteLine($"[equip-re] StorageItem unequip ignored: unsupported slot={equipmentSlot} destination={destinationSlot}");
            return;
        }

        if (_account is null || _character is null)
        {
            return;
        }
        if (!AllowLegacyPlayerMutationFallback(
                "equipment_bag_transfer"))
        {
            return;
        }

        var previousEquipmentEntry = EquipmentSlots.GetEntry(
            _character.Equipment,
            _character.Profession,
            equipmentSlot);
        var previousItemId = CompactItemEntry.Parse(previousEquipmentEntry).Id;
        if (previousItemId == 0)
        {
            Console.WriteLine(
                $"[equip-re] StorageItem unequip ignored: empty equipment slot={equipmentSlot} destination={destinationSlot}");
            await SendEquipmentBagTransferRejectionRefreshAsync(
                equipmentSlot,
                destinationSlot,
                cancellationToken);
            return;
        }

        if (equipmentSlot == EquipmentSlots.Mount &&
            (IsSkillCastPending(MountCatalog.RideSkillId) ||
             _registry.IsRuntimeStatusActive(
                 _session,
                 MountCatalog.RuntimeStatusKind,
                 DateTimeOffset.UtcNow)))
        {
            Console.WriteLine(
                $"[mount] rejected mount removal while Ride is active or pending character={_character.Name} item={previousItemId}");
            await SendEquipmentBagTransferRejectionRefreshAsync(
                equipmentSlot,
                destinationSlot,
                cancellationToken);
            return;
        }

        var unequipEligibility = EquipmentEligibility.ValidateUnequip(
            _character.Profession,
            _character.Equipment,
            equipmentSlot);
        if (!unequipEligibility.Allowed)
        {
            Console.WriteLine(
                $"[mount] rejected unequip character={_character.Name} slot={equipmentSlot}: {unequipEligibility.Reason}");
            await SendEquipmentBagTransferRejectionRefreshAsync(
                equipmentSlot,
                destinationSlot,
                cancellationToken);
            return;
        }

        var previousKitBag = _character.KitBag;
        LegacyPersistenceMetrics.Record(
            LegacyPersistenceOperation.MoveEquipmentToKitBag);
        var updatedCharacter = await _store.MoveEquipmentToKitBagAsync(
            _account.Id,
            _character.Id,
            equipmentSlot,
            kitBagSlot: destinationSlot,
            cancellationToken: cancellationToken);

        if (updatedCharacter is null)
        {
            Console.WriteLine(
                $"[equip-re] StorageItem unequip failed: character={_character.Name} id={_character.Id} slot={equipmentSlot}");
            await SendEquipmentBagTransferRejectionRefreshAsync(
                equipmentSlot,
                destinationSlot,
                cancellationToken);
            return;
        }

        if (previousItemId != 0
            && EquipmentSlots.GetItemId(updatedCharacter.Equipment, updatedCharacter.Profession, equipmentSlot) == previousItemId)
        {
            InstallUpdatedCharacter(updatedCharacter);
            Console.WriteLine(
                $"[equip-re] StorageItem unequip did not move item: character={_character.Name} slot={equipmentSlot} item={previousItemId} destination={destinationSlot}");
            await SendEquipmentBagTransferRejectionRefreshAsync(
                equipmentSlot,
                destinationSlot,
                cancellationToken);
            return;
        }

        var actualDestinationSlot = ResolveMovedKitBagDestination(
            previousKitBag,
            updatedCharacter.KitBag,
            previousEquipmentEntry);
        if (actualDestinationSlot != destinationSlot)
        {
            InstallUpdatedCharacter(updatedCharacter);
            await RefreshActiveCharacterStatsAsync("unequip-destination-mismatch", cancellationToken);
            _registry.UpdateCharacter(_session, _character);
            Console.WriteLine(
                $"[equip-re] StorageItem unequip destination mismatch: character={_character.Name} slot={equipmentSlot} item={previousItemId} actualDestination={actualDestinationSlot} requestedDestination={destinationSlot}");
            await _session.SendAsync(
                BuildLocalPlayerStatusUpdate(),
                cancellationToken,
                "PlayerStatusUpdate");
            await SendEquipmentBagTransferRejectionRefreshAsync(
                equipmentSlot,
                destinationSlot,
                cancellationToken);
            if (actualDestinationSlot is >= 0 and < 96)
            {
                await _session.SendAsync(
                    PacketBuilder.KitBagSlotIndex(_character, actualDestinationSlot),
                    cancellationToken,
                    "RejectedStorageActualKitBagIndexRefresh");
            }
            if (equipmentSlot == EquipmentSlots.Create)
            {
                await RefreshWardrobeLookAsync("unequip-destination-mismatch", cancellationToken); // WARDROBE-JADES
            }
            return;
        }

        InstallUpdatedCharacter(updatedCharacter);
        await RefreshActiveCharacterStatsAsync("unequip", cancellationToken);
        _registry.UpdateCharacter(_session, _character);
        _pendingUnequipFollowup = previousItemId == 0
            ? null
            : new PendingUnequipFollowup(actualDestinationSlot, previousItemId, DateTime.UtcNow);

        var clientEquipmentSlot = PacketBuilder.ToClientEquipmentSlot(equipmentSlot);
        Console.WriteLine(
            $"[equip-re] unequipped character={_character.Name} slot={equipmentSlot} clientSlot={clientEquipmentSlot} previousItem={previousItemId} destination={actualDestinationSlot} requestedDestination={destinationSlot} equipment={PacketBuilder.EnterEquipmentSummary(_character)}");

        await _session.SendAsync(
            BuildLocalPlayerStatusUpdate(),
            cancellationToken,
            "PlayerStatusUpdate");
        await _session.SendAsync(
            PacketBuilder.StorageItemEquipmentBagTransfer(clientEquipmentSlot, actualDestinationSlot),
            cancellationToken,
            "StorageItemUnequipAck");

        await _session.SendAsync(
            PacketBuilder.EquipmentVisualRefresh(
                _character,
                _itemContent?.FashionAppearances),
            cancellationToken,
            "EquipmentVisualRefresh");
        await _session.SendAsync(
            PacketBuilder.EquipmentEffectVisibility(
                LocalPlayerObjectId,
                ResolveEquipmentEffectProjection(_character)),
            cancellationToken,
            "EquipmentEffectVisibility");
        await BroadcastEquipmentRefreshAsync("unequip", cancellationToken);
        if (equipmentSlot == EquipmentSlots.Create &&
            !Godswar.Server.Application.Items.DeerHornFashion.IsDeerHorn(previousItemId)) // DEER-HORN-FASHION: no pet look to undo
        {
            await RefreshWardrobeLookAsync("unequip", cancellationToken); // WARDROBE-JADES: back to the real look
        }
    }

    internal static int ResolveMovedKitBagDestination(
        string previousKitBag,
        string updatedKitBag,
        string movedEquipmentEntry)
    {
        var movedItem = CompactItemEntry.Parse(movedEquipmentEntry);
        if (movedItem.IsEmpty)
        {
            return -1;
        }

        for (var slot = 0; slot < 96; slot++)
        {
            var before = KitBagSlots.GetItem(previousKitBag, slot);
            var after = KitBagSlots.GetItem(updatedKitBag, slot);
            if (before.IsEmpty && after == movedItem)
            {
                return slot;
            }
        }

        return -1;
    }

    private bool TryConsumeUnequipFollowup(int sourceSlot, uint itemId)
    {
        if (_pendingUnequipFollowup is not { } pending)
        {
            return false;
        }

        if (DateTime.UtcNow - pending.CreatedUtc > PendingUnequipFollowupTtl)
        {
            _pendingUnequipFollowup = null;
            return false;
        }

        if (pending.DestinationSlot != sourceSlot || pending.ItemId != itemId)
        {
            return false;
        }

        _pendingUnequipFollowup = null;
        return true;
    }

}
