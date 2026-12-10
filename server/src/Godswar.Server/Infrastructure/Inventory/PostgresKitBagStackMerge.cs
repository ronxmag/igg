using Godswar.Server.State;
using Npgsql;

namespace Godswar.Server.Infrastructure.Inventory;

// ITEM-STACKS: kept out of the legacy broad store so it gains no Npgsql references (B20/data-boundary ratchets); the
// legacy kit-bag move calls it inside its own transaction, after locking both rows.
internal static class PostgresKitBagStackMerge
{
    /// <summary>
    /// ITEM-STACKS: the retail Bag::Move merge (2008 GameCore/Bag.cpp) for two locked kit-bag rows. The 2.51 client
    /// merges a dragged stack onto the same item in its own view and sends only the move (opcode 10052); before
    /// this the server swapped the rows, so the next full bag refresh showed the singles again. Same stack =
    /// <see cref="ItemStackRule"/> (same template with Overlap &gt; 1, same binding, no other item state apart from
    /// quality/grade). The target fills up to min(Overlap, 99); the source keeps the remainder or is deleted
    /// (audited as kitbag-stack-merge). Returns false when the rows are not one stack, so the caller swaps.
    /// </summary>
    internal static async Task<bool> TryMergeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long sourceRowId,
        long destinationRowId,
        CancellationToken cancellationToken)
    {
        if (await ReadPlanAsync(connection, transaction, sourceRowId, destinationRowId, cancellationToken) is not
            { } plan)
        {
            return false;
        }

        var (sourceStack, destinationStack, cap) = plan;

        if (cap <= 1 || sourceStack < 1 || destinationStack < 1)
        {
            return false;
        }

        var total = sourceStack + destinationStack;
        var destinationAfter = Math.Max((int)destinationStack, Math.Min(total, (int)cap));
        var moved = destinationAfter - destinationStack;
        if (moved == 0)
        {
            // The target is already full: retail leaves both cells as they are (no swap).
            return true;
        }

        await using (var command = new NpgsqlCommand("""
            WITH before AS (
                SELECT * FROM character_items WHERE id = @rowId
            ), changed AS (
                UPDATE character_items
                SET stack = @stack, updated_at = now()
                WHERE id = @rowId
                RETURNING id
            )
            INSERT INTO character_item_audit (
                source, action, user_id, item_location, slot_index,
                prop_id, item_quality, item_grade, item_exp, old_item
            )
            SELECT 'kitbag-stack-merge', 'update', b.user_id, b.item_location, b.slot_index,
                   b.prop_id, b.item_quality, b.item_grade, b.item_exp, to_jsonb(b)
            FROM before b JOIN changed c ON c.id = b.id;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("rowId", destinationRowId);
            command.Parameters.AddWithValue("stack", checked((short)destinationAfter));
            await command.ExecuteNonQueryAsync(cancellationToken);
            if (sourceStack - moved > 0)
            {
                command.Parameters.Clear();
                command.Parameters.AddWithValue("rowId", sourceRowId);
                command.Parameters.AddWithValue("stack", checked((short)(sourceStack - moved)));
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        if (sourceStack - moved <= 0)
        {
            await using var delete = new NpgsqlCommand("""
                WITH deleted AS (
                    DELETE FROM character_items WHERE id = @rowId RETURNING *
                )
                INSERT INTO character_item_audit (
                    source, action, user_id, item_location, slot_index,
                    prop_id, item_quality, item_grade, item_exp, old_item
                )
                SELECT 'kitbag-stack-merge', 'delete', user_id, item_location, slot_index,
                       prop_id, item_quality, item_grade, item_exp, to_jsonb(deleted)
                FROM deleted;
                """, connection, transaction);
            delete.Parameters.AddWithValue("rowId", sourceRowId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        return true;
    }


    /// <summary>
    /// ITEM-STACKS (durable move): how many items a merge of the two locked rows would move, without writing.
    /// 0 = not one stack, not stackable, or the target is already full (the caller then swaps, as before).
    /// </summary>
    internal static async Task<int> MovableAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long sourceRowId,
        long destinationRowId,
        CancellationToken cancellationToken)
    {
        if (await ReadPlanAsync(connection, transaction, sourceRowId, destinationRowId, cancellationToken) is not
            { } plan || plan.Cap <= 1 || plan.SourceStack < 1 || plan.DestinationStack < 1)
        {
            return 0;
        }

        return Math.Max(0, Math.Min(plan.SourceStack + plan.DestinationStack, (int)plan.Cap) - plan.DestinationStack);
    }

    /// <summary>
    /// ITEM-STACKS (durable move): whether the two locked rows are one stack whose target is already full (retail
    /// Bag::Move leaves both cells as they are; the legacy move does the same).
    /// </summary>
    internal static async Task<bool> IsFullTargetAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long sourceRowId,
        long destinationRowId,
        CancellationToken cancellationToken) =>
        await ReadPlanAsync(connection, transaction, sourceRowId, destinationRowId, cancellationToken) is { } plan &&
        plan.Cap > 1 && plan.SourceStack >= 1 && plan.DestinationStack >= plan.Cap;

    private static async Task<(short SourceStack, short DestinationStack, short Cap)?> ReadPlanAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long sourceRowId,
        long destinationRowId,
        CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand($$"""
            SELECT s.stack, d.stack,
                   LEAST(GREATEST(CASE WHEN t.stats->>'Overlap' ~ '^[0-9]{1,5}$'
                                       THEN (t.stats->>'Overlap')::int ELSE 1 END, 1), {{ItemStackRule.MaximumStack}})
            FROM character_items s
            JOIN character_items d ON d.id = @destinationRowId
            JOIN item_templates t ON t.id = s.prop_id
            WHERE s.id = @sourceRowId
              AND s.prop_id = d.prop_id
              AND s.bound = d.bound
              AND (to_jsonb(s) - {{ItemStackRule.SqlIgnoredColumns}}) = (to_jsonb(d) - {{ItemStackRule.SqlIgnoredColumns}})
              AND NOT EXISTS (
                  SELECT 1 FROM sealed_pet_items p WHERE p.item_instance_id IN (s.id, d.id));
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("sourceRowId", sourceRowId);
            command.Parameters.AddWithValue("destinationRowId", destinationRowId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return (reader.GetInt16(0), reader.GetInt16(1), checked((short)reader.GetInt32(2)));
        }
    }
}
