using Godswar.Server.Application.Inventory;
using Npgsql;

namespace Godswar.Server.ProtocolChecks;

// ITEM-STACKS (durable move): the secure-transport kit-bag move executor merges a player's drag onto the same stack
// by the shared rule (ItemStackRule / PostgresKitBagStackMerge), exactly like the legacy move: the target fills to
// min(Overlap, 99), the source keeps the rest or is deleted, bound and unbound never merge, a full target is a no-write
// TargetFull (both cells untouched), the bag sort's own moves (KeepStacksApart) swap. Proved against PostgreSQL: receipt, rows, ledger, audit, outbox,
// inventory reconciliation and an exact replay.
internal static partial class
    PostgresKitBagItemMoveCommandIntegrationChecks
{
    private static async Task AssertStackMergeAsync(string connectionString)
    {
        await AssertFullMergeAsync(connectionString);
        await AssertPartialMergeAsync(connectionString);
        await AssertMergeSwapCasesAsync(connectionString);
    }

    private static async Task AssertFullMergeAsync(string connectionString)
    {
        // 4212 Level 3 Sapphire (Overlap 99). Source quality 0 / grade 10 (starter-style) onto 1/1: one stack anyway.
        var fixture = await CreateFixtureAsync(
            connectionString,
            "smerge",
            destinationPresent: true,
            sourceItem: Item(4212, 2, quality: 0, grade: 10),
            destinationItem: Item(4212, 3));
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var operationId = Guid.NewGuid();
        var result = await ExecuteAsync(CreateExecutor(dataSource), fixture, operationId);
        var receipt = RequireReceipt(
            result,
            KitBagItemMoveExecutionDisposition.Committed,
            KitBagItemMoveResultStatus.Stacked,
            "merge onto the same stack");
        Check.True(result.IsSuccess, "a merge is a successful move");
        Check.Equal(fixture.SourceState, receipt.AuthoritativeSourceCompactItemState, "the receipt keeps the before states");
        var state = await ReadStateAsync(connectionString, fixture);
        Check.Equal(1L, state.InventoryRevision, "merge revision");
        Check.Equal(0L, state.SourceItemId, "the source cell is empty after a full merge");
        Check.Equal(fixture.DestinationItemId!.Value, state.DestinationItemId, "the destination row stays");
        Check.Equal(0L, state.TemporaryItemCount, "no temporary row");
        Check.Equal(1L, state.InboxCount, "one command inbox row");
        Check.Equal(1L, state.OutboxCount, "one outbox event");
        Check.Equal(2L, state.LedgerCount, "two ledger rows");
        Check.True(state.IsReconciled, "the merged inventory reconciles with its ledger");
        var stacks = await ReadStacksAsync(connectionString, fixture);
        Check.Equal("13:5:1", stacks, "destination holds 2 + 3 = 5, still bound");
        Check.Equal(
            "0:delete,1:update",
            await ReadLedgerKindsAsync(connectionString, fixture),
            "ledger: the source row deleted, the destination row updated");
        Check.Equal(
            "delete,update",
            await ReadMergeAuditAsync(connectionString, fixture),
            "kitbag-stack-merge audit rows for both rows");

        var replay = await ExecuteAsync(CreateExecutor(dataSource), fixture, operationId);
        RequireReceipt(
            replay,
            KitBagItemMoveExecutionDisposition.Duplicate,
            KitBagItemMoveResultStatus.Stacked,
            "an exact replay of the merge");
        Check.Equal("13:5:1", await ReadStacksAsync(connectionString, fixture), "a replay merges nothing again");
        Check.Equal(1L, (await ReadStateAsync(connectionString, fixture)).InventoryRevision, "a replay keeps the revision");
    }

    private static async Task AssertPartialMergeAsync(string connectionString)
    {
        var fixture = await CreateFixtureAsync(
            connectionString,
            "spart",
            destinationPresent: true,
            sourceItem: Item(4212, 5),
            destinationItem: Item(4212, 97));
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        RequireReceipt(
            await ExecuteAsync(CreateExecutor(dataSource), fixture, Guid.NewGuid()),
            KitBagItemMoveExecutionDisposition.Committed,
            KitBagItemMoveResultStatus.Stacked,
            "5 onto 97");
        Check.Equal("12:3:1,13:99:1", await ReadStacksAsync(connectionString, fixture),
            "the target fills to 99 and the source keeps 3");
        Check.Equal("0:update,1:update", await ReadLedgerKindsAsync(connectionString, fixture),
            "ledger: both rows updated");
        Check.True((await ReadStateAsync(connectionString, fixture)).IsReconciled, "the partial merge reconciles");
    }

    private static async Task AssertMergeSwapCasesAsync(string connectionString)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);

        var bound = await CreateFixtureAsync(
            connectionString,
            "sbound",
            destinationPresent: true,
            sourceItem: Item(4212, 2),
            destinationItem: Item(4212, 3) with { Bound = 0 });
        RequireReceipt(
            await ExecuteAsync(CreateExecutor(dataSource), bound, Guid.NewGuid()),
            KitBagItemMoveExecutionDisposition.Committed,
            KitBagItemMoveResultStatus.Swapped,
            "bound onto unbound");
        Check.Equal("12:3:0,13:2:1", await ReadStacksAsync(connectionString, bound),
            "bound and unbound never merge: they swap and keep their binding");

        var full = await CreateFixtureAsync(
            connectionString,
            "sfull",
            destinationPresent: true,
            sourceItem: Item(4212, 3),
            destinationItem: Item(4212, 99));
        var fullOperation = Guid.NewGuid();
        var fullReceipt = RequireReceipt(
            await ExecuteAsync(CreateExecutor(dataSource), full, fullOperation),
            KitBagItemMoveExecutionDisposition.TerminalRejected,
            KitBagItemMoveResultStatus.TargetFull,
            "onto a full stack");
        Check.True(fullReceipt.OutboxEventId is null, "a full target writes no outbox event");
        Check.Equal("12:3:1,13:99:1", await ReadStacksAsync(connectionString, full),
            "a full target leaves both cells as they are (retail and legacy)");
        var fullState = await ReadStateAsync(connectionString, full);
        Check.Equal(0L, fullState.InventoryRevision, "a full target does not advance the inventory revision");
        Check.Equal(0L, fullState.LedgerCount, "a full target writes no ledger row");
        Check.Equal(0L, fullState.OutboxCount, "a full target writes no outbox event");
        Check.Equal(1L, fullState.InboxCount, "a full target is stored once in the command inbox");
        Check.Equal("", await ReadMergeAuditAsync(connectionString, full), "a full target writes no merge audit");
        Check.True(fullState.IsReconciled, "a full target keeps the inventory reconciled");
        RequireReceipt(
            await ExecuteAsync(CreateExecutor(dataSource), full, fullOperation),
            KitBagItemMoveExecutionDisposition.Duplicate,
            KitBagItemMoveResultStatus.TargetFull,
            "an exact replay of the full-target drop");
        Check.Equal("12:3:1,13:99:1", await ReadStacksAsync(connectionString, full), "the replay changes nothing");

        var fullSort = await CreateFixtureAsync(
            connectionString,
            "sfsort",
            destinationPresent: true,
            sourceItem: Item(4212, 3),
            destinationItem: Item(4212, 99));
        RequireReceipt(
            await ExecuteAsync(CreateExecutor(dataSource), fullSort, Guid.NewGuid(), keepStacksApart: true),
            KitBagItemMoveExecutionDisposition.Committed,
            KitBagItemMoveResultStatus.Swapped,
            "the bag sort onto a full stack");
        Check.Equal("12:99:1,13:3:1", await ReadStacksAsync(connectionString, fullSort),
            "the sort's permutation still swaps a full stack");

        var sort = await CreateFixtureAsync(
            connectionString,
            "ssort",
            destinationPresent: true,
            sourceItem: Item(4212, 2),
            destinationItem: Item(4212, 3));
        RequireReceipt(
            await ExecuteAsync(CreateExecutor(dataSource), sort, Guid.NewGuid(), keepStacksApart: true),
            KitBagItemMoveExecutionDisposition.Committed,
            KitBagItemMoveResultStatus.Swapped,
            "the bag sort's move");
        Check.Equal("12:3:1,13:2:1", await ReadStacksAsync(connectionString, sort),
            "the sort's permutation swaps and never merges");

        var other = await CreateFixtureAsync(
            connectionString,
            "sother",
            destinationPresent: true,
            sourceItem: Item(4212, 2),
            destinationItem: Item(4213, 3));
        RequireReceipt(
            await ExecuteAsync(CreateExecutor(dataSource), other, Guid.NewGuid()),
            KitBagItemMoveExecutionDisposition.Committed,
            KitBagItemMoveResultStatus.Swapped,
            "different items");
    }

    private static async Task<string> ReadStacksAsync(string connectionString, MoveFixture fixture)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(string_agg(slot_index || ':' || stack || ':' || bound, ',' ORDER BY slot_index), '')
            FROM public.character_items
            WHERE user_id = @characterId AND item_location = 1;
            """,
            connection);
        command.Parameters.AddWithValue("characterId", fixture.CharacterId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> ReadLedgerKindsAsync(string connectionString, MoveFixture fixture)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(string_agg(entry_ordinal || ':' || mutation_kind, ',' ORDER BY entry_ordinal), '')
            FROM public.character_inventory_ledger
            WHERE account_id = @accountId AND character_id = @characterId AND inventory_revision = 1;
            """,
            connection);
        command.Parameters.AddWithValue("accountId", fixture.AccountId);
        command.Parameters.AddWithValue("characterId", fixture.CharacterId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> ReadMergeAuditAsync(string connectionString, MoveFixture fixture)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(string_agg(action, ',' ORDER BY action), '')
            FROM public.character_item_audit
            WHERE user_id = @characterId AND source = 'kitbag-stack-merge';
            """,
            connection);
        command.Parameters.AddWithValue("characterId", fixture.CharacterId);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
