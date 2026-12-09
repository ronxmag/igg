using Godswar.Server.Application.Commands;
using Godswar.Server.Application.Pets;
using Godswar.Server.State;
using Npgsql;

namespace Godswar.Server.Infrastructure.Pets;

internal sealed partial class PostgresPetDurableCommandExecutor
{
    /// <summary>
    /// WARDROBE-JADES (the admin bt2 o1): the Pet Manager trades one stock Magic Jade (11050-11094, species N) for the
    /// Wardrobe Jade of species N (11150-11194), 1:1, inside the Pet Manager utility family (durable receipt,
    /// pet_operation_audit verb <c>trade_wardrobe_jade</c>, inventory ledger). No pet is involved.
    /// </summary>
    /// <remarks>
    /// The selected stack is locked first. A single jade becomes the Wardrobe Jade in place; from a stack one is
    /// consumed and the Wardrobe Jade goes to the first empty open bag cell (none: bag full, nothing changes). The
    /// Wardrobe Jade keeps the Magic Jade's bound flag (a bound jade never yields a tradeable one) and is bound
    /// anyway when it first enters the Tool cell. A duplicate operation id replays the stored receipt.
    /// </remarks>
    private async Task<PetTransition> ExecuteWardrobeJadeTradeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CommandEnvelope<PetManagerUtilityCommand> envelope,
        LockedCharacter character,
        CancellationToken cancellationToken)
    {
        var operation = envelope.Command.Operation;
        var bagSlot = envelope.Command.KitBagSlot;
        if (!PetWardrobeJadePolicy.IsEnabled)
        {
            return RejectUtility(operation, PetDurableReceiptStatus.PetManagerPetUnavailable, kitBagSlot: bagSlot);
        }

        var source = await LockBagItemAsync(
            connection, transaction, envelope.Subject.CharacterId, bagSlot, cancellationToken);
        if (source is null || source.PropId <= 0 ||
            !PetWardrobeJadeCatalog.TryGetForMagicJade(checked((uint)source.PropId), out var wardrobeItemId) ||
            !_petContent.TryGetSpeciesByMagicJadeItemId(checked((uint)source.PropId), out _) ||
            !EquipmentSlots.IsWardrobeJade(_itemContent.Templates, wardrobeItemId))
        {
            return RejectUtility(operation, PetDurableReceiptStatus.PetManagerMaterialNotFound, kitBagSlot: bagSlot);
        }

        var targetSlot = source.Stack == 1
            ? bagSlot
            : await LockFirstEmptyUtilityBagSlotAsync(
                connection, transaction, envelope.Subject.CharacterId, cancellationToken);
        if (!targetSlot.HasValue)
        {
            return RejectUtility(operation, PetDurableReceiptStatus.PetManagerBagFull, kitBagSlot: bagSlot);
        }

        var mutations = new List<InventoryMutation>(2);
        CreatedUtilityItem created;
        if (source.Stack == 1)
        {
            created = await ReplaceMagicJadeWithWardrobeJadeAsync(
                connection, transaction, envelope.Subject.CharacterId, bagSlot, source,
                checked((int)wardrobeItemId), cancellationToken);
            mutations.Add(new InventoryMutation(
                created.ItemId, "update", source.BeforeState, created.AfterState,
                "pet_manager_wardrobe_jade_trade", 0));
        }
        else
        {
            var consumed = await ConsumeOneStackItemAsync(
                connection, transaction, envelope.Subject.CharacterId, bagSlot, source, cancellationToken);
            created = await InsertUtilityItemAsync(
                connection, transaction, envelope.Subject.CharacterId, targetSlot.Value,
                checked((int)wardrobeItemId), cancellationToken, isBound: source.Bound);
            mutations.Add(new InventoryMutation(
                source.ItemId, consumed.MutationKind, source.BeforeState, consumed.AfterState,
                "pet_manager_magic_jade_traded", 0));
            mutations.Add(new InventoryMutation(
                created.ItemId, "add", null, created.AfterState,
                "pet_manager_wardrobe_jade_trade", 0));
        }

        var inventoryRevision = await AdvanceInventoryRevisionAsync(
            connection, transaction, envelope.Subject.CharacterId, character.InventoryRevision, cancellationToken);
        for (var index = 0; index < mutations.Count; index++)
        {
            mutations[index] = mutations[index] with { InventoryRevision = inventoryRevision };
        }
        var evidence = UtilityEvidence(
            operation,
            itemTemplateId: checked((int)wardrobeItemId),
            itemInstanceId: created.ItemId,
            kitBagSlot: targetSlot.Value);
        return UtilityTransition(
            PetDurableReceiptStatus.PetWardrobeJadeTraded,
            evidence,
            kitBagSlot: targetSlot.Value,
            mutations: mutations);
    }

    private async Task<CreatedUtilityItem> ReplaceMagicJadeWithWardrobeJadeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int characterId,
        int bagSlot,
        LockedBagItem source,
        int wardrobeItemId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            """
            UPDATE public.character_items
            SET prop_id = @wardrobeItemId,
                item_quality = 1,
                item_grade = 1,
                stack = 1,
                updated_at = transaction_timestamp()
            WHERE id = @itemId
              AND user_id = @characterId
              AND item_location = 1
              AND slot_index = @bagSlot
              AND prop_id = @magicJadeItemId
              AND stack = 1
            RETURNING id, to_jsonb(character_items)::text;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("wardrobeItemId", wardrobeItemId);
        command.Parameters.AddWithValue("itemId", source.ItemId);
        command.Parameters.AddWithValue("characterId", characterId);
        command.Parameters.AddWithValue("bagSlot", checked((short)bagSlot));
        command.Parameters.AddWithValue("magicJadeItemId", source.PropId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidDataException("The Magic Jade was not traded exactly once.");
        }
        return new(reader.GetInt64(0), reader.GetString(1));
    }
}
