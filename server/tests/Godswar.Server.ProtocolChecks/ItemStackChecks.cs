using System.Text.RegularExpressions;
using Godswar.Server.Game;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// ITEM-STACKS (the admin, 25 Nov: EXP Stone 4s "stacked ... then opened the stack and the items unsorted into singles
// again"). The 2.51 client merges a dragged stack onto the same item (retail Bag::Move) and sends only the move
// (10052); the server swapped the rows, so the next full bag refresh showed the singles. One shared stack rule now
// drives the bag move, the grant planner, /give and /admin/item/add, and the warehouse; no stack exceeds 99.
internal static class ItemStackChecks
{
    public const string CheckName = "ITEM-STACKS one stack rule (retail Bag::Move), merge on drag, no stack above 99";

    public static Task RunAsync()
    {
        CheckRule();
        CheckMerge();
        CheckCaps();
        CheckPlanner();
        CheckWiring();
        CheckWarehouse();
        CheckSplit();
        CheckDurableMove();
        CheckNoTemplateAbove99();
        CheckWarehouseClientView();
        return Task.CompletedTask;
    }

    private static CompactItemEntry Item(string compact) => CompactItemEntry.Parse(compact);

    private static void CheckRule()
    {
        var stone = Item("[4173,,,,,,1,1,0,1,0]");
        Check.True(ItemStackRule.CanMerge(stone, stone with { Stack = 7 }), "same item, same binding = one stack");
        Check.True(!ItemStackRule.CanMerge(stone, stone with { Bound = 1 }),
            "a bound and an unbound stack never merge (retail Bag::Move compares m_Binding)");
        Check.True(!ItemStackRule.CanMerge(stone, Item("[4172,,,,,,1,1,0,1,0]")), "different items never merge");
        Check.True(ItemStackRule.CanMerge(Item("[4000,,,,,,0,10,1,1,0]"), Item("[4000,,,,,,1,1,1,5,0]")),
            "the starter potion (quality 0 / grade 10) stacks with a bought one (1/1)");
        Check.True(!ItemStackRule.CanMerge(stone, stone with { Attribute1 = 20 }), "appended attributes split a stack");
        Check.True(!ItemStackRule.CanMerge(stone, stone with { Exp = 5 }), "item experience splits a stack");
        Check.True(!ItemStackRule.CanMerge(stone, stone with { HolySuitCode = 101 }), "holy suit state splits a stack");
        Check.True(!ItemStackRule.CanMerge(stone, stone with { LinkedSealedPetId = 9 }), "a sealed pet never merges");
        Check.True(!ItemStackRule.CanMerge(default, default), "empty cells are not a stack");
        Check.True(Godswar.Server.Infrastructure.Inventory.PostgresCapitalShopPurchaseStore.IsCapitalShopStackCompatible(
                Item("[4000,,,,,,0,10,1,1,0]"), Item("[4000,,,,,,1,1,1,1,0]")),
            "an NPC-shop potion tops up the starter potion stack (the shop uses the shared rule)");
        Check.True(ItemStackRule.SqlIgnoredColumns.Contains("'item_quality'") &&
                   ItemStackRule.SqlIgnoredColumns.Contains("'item_grade'") &&
                   !ItemStackRule.SqlIgnoredColumns.Contains("'bound'") &&
                   !ItemStackRule.SqlIgnoredColumns.Contains("'expires_at'") &&
                   !ItemStackRule.SqlIgnoredColumns.Contains("'item_exp'"),
            "the SQL form ignores only id, slot, count, timestamps, quality and grade");
    }

    private static void CheckMerge()
    {
        var single = Item("[4173,,,,,,1,1,0,1,0]");
        Check.True(ItemStackRule.TryMerge(single, single with { Stack = 3 }, 99, out var source, out var target),
            "a single merges onto a stack of 3");
        Check.True(source.IsEmpty && target.Stack == 4, "1 + 3 = one stack of 4, the source cell empties");

        Check.True(ItemStackRule.TryMerge(single with { Stack = 5 }, single with { Stack = 98 }, 99, out source, out target),
            "5 onto 98 merges");
        Check.Equal((short)99, target.Stack, "98 + 5: the target fills to 99");
        Check.Equal((short)4, source.Stack, "98 + 5: the source keeps the remainder of 4");

        Check.True(ItemStackRule.TryMerge(single with { Stack = 3 }, single with { Stack = 99 }, 99, out source, out target),
            "3 onto a full 99 is a merge with nothing to move");
        Check.True(source.Stack == 3 && target.Stack == 99, "a full target leaves both cells as they were (no swap)");

        Check.True(!ItemStackRule.TryMerge(single, single with { Bound = 1 }, 99, out source, out target) &&
                   source == single && target.Bound == 1, "bound + unbound: no merge, nothing changes (the move swaps)");
        Check.True(!ItemStackRule.TryMerge(single, single, 1, out _, out _), "an Overlap 1 item never merges");
        Check.True(ItemStackRule.TryMerge(single with { Stack = 90 }, single with { Stack = 90 }, 255, out _, out target) &&
                   target.Stack == 99, "a cap above 99 is clamped to 99");
    }

    private static void CheckCaps()
    {
        Check.Equal((short)99, ItemStackRule.ReadCap("{\"Overlap\":\"99\"}"), "Overlap 99 reads as 99");
        Check.Equal((short)99, ItemStackRule.ReadCap("{\"Overlap\":\"255\"}"), "Overlap 255 is clamped to 99");
        Check.Equal((short)99, ItemStackRule.ReadCap("{\"Overlap\":127}"), "a numeric Overlap is clamped too");
        Check.Equal((short)1, ItemStackRule.ReadCap("{\"ID\":\"1\"}"), "no Overlap = 1");
        Check.Equal((short)1, ItemStackRule.ReadCap("not json"), "unreadable stats = 1");
        Check.Equal((short)6, ItemStackRule.ReadCap("{\"Overlap\":\"6\"}"), "a cap below 99 is kept");
        Check.Equal((short)99, GameClientHandler.ReadItemStackCapForOperator("{\"Overlap\":\"255\"}"),
            "/give splits by at most 99 (it used to allow 255)");
    }

    private static void CheckPlanner()
    {
        var bag = KitBagSlots.SetSlot(GameDefaults.EmptyKitBag, 0, "[4173,,,,,,1,1,0,3,0]");
        bag = KitBagSlots.SetSlot(bag, 1, "[4173,,,,,,1,1,1,3,0]");
        bag = KitBagSlots.SetSlot(bag, 2, "[4173,20,,,,,1,1,0,3,0]");
        Check.True(KitBagItemGrantPlanner.TryAdd(bag, 4173, 2, 99, 0, out var after, 24), "two stones fit");
        Check.Equal((short)5, KitBagSlots.GetItem(after, 0).Stack, "the grant tops up the matching unbound stack");
        Check.Equal((short)3, KitBagSlots.GetItem(after, 1).Stack, "the bound stack is not topped up by an unbound grant");
        Check.Equal((short)3, KitBagSlots.GetItem(after, 2).Stack, "a stack with item state is not topped up");

        Check.True(KitBagItemGrantPlanner.TryAdd(GameDefaults.EmptyKitBag, 4230, 120, 255, 0, out after, 24),
            "120 crystals fit two cells");
        Check.Equal((short)99, KitBagSlots.GetItem(after, 0).Stack, "the planner never writes a stack above 99");
        Check.Equal((short)21, KitBagSlots.GetItem(after, 1).Stack, "the rest goes to the next cell");
    }

    private static void CheckWiring()
    {
        var root = FindServerRoot();
        string Read(string relative) => File.ReadAllText(Path.Combine(root, "src", "Godswar.Server", relative));
        var equipment = Read("Game/GameClientHandler.Equipment.cs");
        Check.True(equipment.Contains("mergeStacks: true", StringComparison.Ordinal),
            "the player's bag drag (10052) asks the store to merge stacks");
        Check.True(equipment.Contains("KitBagMutationDeletionAcknowledgements(previousKitBag, after)", StringComparison.Ordinal) &&
                   equipment.Contains("await SendKitBagRefreshAsync(cancellationToken);", StringComparison.Ordinal),
            "after a same-item drag the client gets delete acks for the changed cells and the full bag");
        Check.True(Read("Game/GameClientHandler.OperatorCommands.cs").Contains("        short bound = 0;", StringComparison.Ordinal),
            "/give with no bound argument gives a tradeable item, as before (only the stack top-up and the 99 cap changed)");
        // W52 (od1): the sort now has a combine step that merges (mergeStacks: merge); its permutation swaps still never do.
        var sortSource = Read("Game/GameClientHandler.SortCommands.cs");
        Check.True(sortSource.Contains("mergeStacks: merge", StringComparison.Ordinal) &&
                   !sortSource.Contains("mergeStacks: true", StringComparison.Ordinal),
            "the bag sort merges only in its combine step (merge: true); the permutation swaps never merge");
        var store = Read("State/PostgresGameStore.Inventory.Movement.cs");
        var merge = Read("Infrastructure/Inventory/PostgresKitBagStackMerge.cs");
        Check.True(store.Contains("PostgresKitBagStackMerge.TryMergeAsync", StringComparison.Ordinal) &&
                   store.Contains("else if (mergeStacks &&", StringComparison.Ordinal),
            "the store's bag move merges only when asked (mergeStacks)");
        Check.True(merge.Contains("ItemStackRule.SqlIgnoredColumns", StringComparison.Ordinal) &&
                   merge.Contains("ItemStackRule.MaximumStack", StringComparison.Ordinal) &&
                   merge.Contains("s.bound = d.bound", StringComparison.Ordinal) &&
                   merge.Contains("sealed_pet_items", StringComparison.Ordinal) &&
                   merge.Contains("'kitbag-stack-merge'", StringComparison.Ordinal),
            "the store merge uses the shared rule, the 99 cap, equal binding, no sealed pet, and is audited");
        Check.True(Read("Infrastructure/Warehouse/PostgresWarehouseTransferCommandExecutor.State.Helpers.cs")
                .Contains("ItemStackRule.CanMerge(first, second)", StringComparison.Ordinal),
            "the warehouse stacks by the same rule");
        var operatorStore = Read("Infrastructure/Operators/PostgresOperatorStore.cs");
        Check.True(operatorStore.Contains("stackCap = ItemStackRule.ClampCap(stackCap);", StringComparison.Ordinal) &&
                   operatorStore.Contains("(int)ItemStackRule.MaximumStack", StringComparison.Ordinal),
            "/give, /admin/item/add and /itemset stack never go above 99");
    }

    // ITEM-STACKS: a warehouse drop onto an occupied cell (deposit, withdraw or a move inside the warehouse).
    private static void CheckWarehouse()
    {
        var one = Item("[4173,,,,,,1,1,0,1,0]");
        Check.Equal("(1, 0)",
            Decide(one, one with { Stack = 2 }, 99),
            "warehouse: a single onto 2 moves 1 and empties the source");
        Check.Equal("(2, 3)",
            Decide(one with { Stack = 5 }, one with { Stack = 97 }, 99),
            "warehouse: 5 onto 97 moves 2 (99) and leaves 3");
        Check.Equal("null",
            Decide(one, one with { Bound = 1 }, 99),
            "warehouse: bound and unbound never merge (the old swap)");
        Check.Equal("null",
            Decide(one with { Stack = 3 }, one with { Stack = 99 }, 99),
            "warehouse: a full target is not a merge (the old swap; nothing is lost)");
        Check.Equal("null",
            Decide(one, one, 1),
            "warehouse: an Overlap 1 item never merges");
        Check.Equal("(1, 0)",
            Decide(
                Item("[4000,,,,,,1,1,1,1,0]"), Item("[4000,,,,,,0,10,1,4,0]"), 99),
            "warehouse: quality/grade do not split a stack");
        var root = FindServerRoot();
        var plan = File.ReadAllText(Path.Combine(root, "src", "Godswar.Server", "Infrastructure", "Warehouse",
            "PostgresWarehouseTransferCommandExecutor.State.cs"));
        var explicitStart = plan.IndexOf("private TransferPlan PlanExplicitMutation(", StringComparison.Ordinal);
        var merge = plan.IndexOf("TryPlanExplicitStack(command, endpoints, source, destination)", explicitStart, StringComparison.Ordinal);
        var swap = plan.IndexOf("WarehouseTransferResultStatus.Swapped", explicitStart, StringComparison.Ordinal);
        Check.True(explicitStart > 0 && merge > explicitStart && merge < swap,
            "an explicit warehouse drop tries the merge before it falls back to the swap");
        Check.True(plan.Contains("[destination],", StringComparison.Ordinal),
            "the explicit merge is applied by the existing Stacked path (one target, audited like every transfer)");
    }

    private static string Decide(CompactItemEntry source, CompactItemEntry target, int cap) =>
        Godswar.Server.Infrastructure.Warehouse.WarehouseExplicitStackDecision.Decide(source, target, cap)?.ToString() ?? "null";

    // ITEM-STACKS: stack split, 2.51 C2S 10058 (16-byte MSG_BREAK_ITEM) and the 20-byte echo.
    private static void CheckSplit()
    {
        Check.Equal((ushort)10058, Godswar.Server.Protocol.Opcodes.SplitStack, "the split opcode is 10058");
        var frame = new byte[] { 2, 0, 0, 0, 2, 0, 1, 0, 10, 0, 3, 0 };
        Check.True(GameClientHandler.TryReadSplitStack(frame, out var request) &&
                   request == new GameClientHandler.SplitStackRequest(2, 2, 34, 3),
            "flag 2, page 0 cell 2 -> page 1 cell 10, count 3");
        Check.True(GameClientHandler.TryReadSplitStack(new byte[] { 0, 0, 0, 0, 2, 0, 255, 255, 255, 255, 0, 0 }, out request) &&
                   request.Flags == 0 && request.TargetSlot == -1, "the dialog-open frame (flag 0, no target) parses");
        Check.True(!GameClientHandler.TryReadSplitStack(new byte[] { 2, 0, 4, 0, 2, 0, 0, 0, 0, 0, 1, 0 }, out _),
            "page 4 does not exist");
        Check.True(!GameClientHandler.TryReadSplitStack(new byte[16], out _), "only the 16-byte frame is a split");
        var echo = GameClientHandler.SplitStackEcho(2, 2, 34, 3);
        Check.True(echo.Length == 20 && echo[2] == 0x4a && echo[3] == 0x27 && echo[8] == 2 && echo[12] == 2 &&
                   echo[14] == 1 && echo[16] == 10 && echo[18] == 3,
            "the echo is the client's 20-byte receive shape (flags at +8)");
        var root = FindServerRoot();
        var tx = File.ReadAllText(Path.Combine(root, "src", "Godswar.Server", "Infrastructure", "EventsNpc", "EventsNpcTransaction.cs"));
        Check.True(tx.Contains("if (count < 1 || count >= stack)", StringComparison.Ordinal) &&
                   tx.Contains("target occupied", StringComparison.Ordinal) &&
                   tx.Contains("if (cap <= 1) return \"does not stack\";", StringComparison.Ordinal) &&
                   tx.Contains("WHERE id = @id AND user_id = @c AND stack = @before", StringComparison.Ordinal) &&
                   tx.Contains("'kitbag-stack-split'", StringComparison.Ordinal) &&
                   tx.Contains("column_name NOT IN ('id', 'slot_index', 'stack', 'created_at', 'updated_at')", StringComparison.Ordinal),
            "a split copies every other column, needs 1 <= count < stack, an empty target and a stacking item, and is audited");
        var handler = File.ReadAllText(Path.Combine(root, "src", "Godswar.Server", "Game", "GameClientHandler.Dispatch.cs"));
        Check.True(handler.Contains("case Opcodes.SplitStack:", StringComparison.Ordinal), "10058 is dispatched");
    }

    // ITEM-STACKS: the secure-transport durable move (PostgresKitBagItemMoveCommandExecutor). Its database behaviour is
    // proved by "PostgreSQL durable kit-bag item-move transactions" (needs GODSWAR_TEST_POSTGRES_CONNECTION_STRING);
    // these are the parts that need no database.
    private static void CheckDurableMove()
    {
        const string source = "[4212,,,,,,1,1,1,2,0]";
        const string destination = "[4212,,,,,,1,1,1,3,0]";
        var receipt = new Godswar.Server.Application.Inventory.KitBagItemMoveExecutionReceipt(
            7, 12, 13, Godswar.Server.Application.Inventory.KitBagItemMoveResultStatus.Stacked,
            source, destination, source, destination, 1, "audit:item-stacks", Guid.NewGuid());
        var committed = Godswar.Server.Application.Inventory.KitBagItemMoveExecutionResult.Committed(receipt);
        Check.True(committed.IsSuccess, "a Stacked receipt is a committed, successful move");
        var decoded = Godswar.Server.Infrastructure.Inventory.KitBagItemMovePersistenceCodec.Decode(
            Godswar.Server.Infrastructure.Inventory.KitBagItemMovePersistenceCodec.Encode(receipt));
        Check.Equal((int)receipt.Status, (int)decoded.Status, "a Stacked receipt survives the stored-result codec");
        Check.Equal("stacked",
            Godswar.Server.Infrastructure.Inventory.KitBagItemMovePersistenceCodec.ResultCode(receipt.Status),
            "the inbox result code is 'stacked'");
        Check.Throws<ArgumentException>(() => new Godswar.Server.Application.Inventory.KitBagItemMoveExecutionReceipt(
                7, 12, 13, Godswar.Server.Application.Inventory.KitBagItemMoveResultStatus.Stacked,
                source, "[]", source, "[]", 1, "audit:item-stacks", Guid.NewGuid()),
            "a merge needs an occupied destination");
        Check.Throws<ArgumentException>(() => new Godswar.Server.Application.Inventory.KitBagItemMoveExecutionReceipt(
                7, 12, 13, Godswar.Server.Application.Inventory.KitBagItemMoveResultStatus.Stacked,
                source, "[4213,,,,,,1,1,1,3,0]", source, "[4213,,,,,,1,1,1,3,0]", 1, "audit:item-stacks", Guid.NewGuid()),
            "a merge needs the same item on both cells");
        Check.Throws<ArgumentException>(() => Godswar.Server.Application.Inventory.KitBagItemMoveExecutionResult.TerminalRejected(receipt),
            "a merge is never a terminal rejection");
        var targetFull = new Godswar.Server.Application.Inventory.KitBagItemMoveExecutionReceipt(
            7, 12, 13, Godswar.Server.Application.Inventory.KitBagItemMoveResultStatus.TargetFull,
            source, "[4212,,,,,,1,1,1,99,0]", source, "[4212,,,,,,1,1,1,99,0]", 0, "audit:item-stacks", null);
        Check.True(!Godswar.Server.Application.Inventory.KitBagItemMoveExecutionResult.TerminalRejected(targetFull).IsSuccess,
            "a full target is stored as a no-write rejection");
        Check.Equal("target_full",
            Godswar.Server.Infrastructure.Inventory.KitBagItemMovePersistenceCodec.ResultCode(targetFull.Status),
            "the inbox result code is 'target_full'");
        Check.Throws<ArgumentException>(() => new Godswar.Server.Application.Inventory.KitBagItemMoveExecutionReceipt(
                7, 12, 13, Godswar.Server.Application.Inventory.KitBagItemMoveResultStatus.TargetFull,
                source, "[4212,,,,,,1,1,1,99,0]", source, "[4212,,,,,,1,1,1,99,0]", 1, "audit:item-stacks", Guid.NewGuid()),
            "a full target never carries an outbox event");

        var root = FindServerRoot();
        string Read(string relative) => File.ReadAllText(Path.Combine(root, "src", "Godswar.Server", relative));
        var executor = Read("Infrastructure/Inventory/PostgresKitBagItemMoveCommandExecutor.cs");
        Check.True(executor.Contains("!context.Command.KeepStacksApart", StringComparison.Ordinal) &&
                   executor.Contains("PostgresKitBagStackMerge.MovableAsync(", StringComparison.Ordinal),
            "the durable move merges with the shared rule unless the move is the sort's");
        Check.True(Read("Infrastructure/Inventory/PostgresKitBagItemMoveCommandExecutor.Movement.cs")
                .Contains("PostgresKitBagStackMerge.TryMergeAsync(", StringComparison.Ordinal),
            "the durable merge is written by the same code as the legacy merge (audited kitbag-stack-merge)");
        // W52 (od1): the sort's permutation still keeps stacks apart; only its combine step (merge: true) merges.
        Check.True(Read("Game/GameClientHandler.SortCommands.cs").Contains("keepStacksApart: !merge", StringComparison.Ordinal),
            "the durable bag sort keeps plain swaps (only the W52 combine step merges)");
        // KeepStacksApart is not in the replay hash, so only callers with fresh one-off operation ids may set it.
        var setters = Directory.EnumerateFiles(Path.Combine(root, "src", "Godswar.Server"), "*.cs", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("keepStacksApart: true", StringComparison.Ordinal) ||
                           File.ReadAllText(file).Contains("keepStacksApart: !merge", StringComparison.Ordinal) || // W52 od1
                           File.ReadAllText(file).Contains("KeepStacksApart = true", StringComparison.Ordinal))
            .Select(file => Path.GetFileName(file))
            .ToArray();
        Check.True(setters.SequenceEqual(["GameClientHandler.SortCommands.cs"]),
            "only the bag sort (fresh Guid per move) sets KeepStacksApart: " + string.Join(", ", setters));
        Check.True(Read("Game/GameClientHandler.DurableKitBagMove.cs").Contains("IsDurableStackCase(receipt)", StringComparison.Ordinal),
            "a durable same-item drop sends delete acks for the changed cells before the full bag " +
            "(packet order checked by the durable kit-bag move handler checks)");
        Check.True(Read("Infrastructure/Inventory/CharacterInventoryOutboxConsumer.KitBagMove.cs")
                .Contains("KitBagItemMoveResultStatus.Stacked", StringComparison.Ordinal),
            "the outbox consumer accepts a Stacked event");
    }

    // the admin's hard rule: no item data in the repo (generated seeds, content baselines, migrations, SQL) declares an
    // Overlap above 99.
    private static void CheckNoTemplateAbove99()
    {
        var root = FindServerRoot();
        var pattern = new Regex(
            "(?:\\\\?\"Overlap\\\\?\"\\s*[:=]\\s*\\\\?\"?|\\[\"Overlap\"\\]\\s*=\\s*\"|Overlap=\\\\?\")(\\d+)",
            RegexOptions.CultureInvariant);
        var scanned = 0;
        var offenders = new List<string>();
        foreach (var directory in new[] { "src", "database" })
        {
            var path = Path.Combine(root, directory);
            if (!Directory.Exists(path))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories))
            {
                if (!(file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".sql", StringComparison.Ordinal) ||
                      file.EndsWith(".json", StringComparison.Ordinal)) ||
                    file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                    file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (Match match in pattern.Matches(File.ReadAllText(file)))
                {
                    scanned++;
                    if (int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) > 99)
                    {
                        offenders.Add($"{Path.GetRelativePath(root, file)}: {match.Value}");
                    }
                }
            }
        }

        Check.True(scanned > 1000, $"the Overlap scan found the item data ({scanned} declarations)");
        Check.True(offenders.Count == 0, "no item declares a stack above 99: " + string.Join("; ", offenders.Take(10)));
        // the raw Overlap, not ItemStackRule.ReadCap (which clamps and so could never fail this)
        var raw = ClientCatalogItemSeeds.All
            .Select(seed => (seed.Id, Overlap: RawOverlap(seed.StatsJson)))
            .ToArray();
        Check.True(raw.Count(item => item.Overlap > 1) > 100, "the client catalog has stackable items to check");
        Check.True(raw.All(item => item.Overlap <= 99),
            "every client-catalog template stacks to at most 99: " +
            string.Join(", ", raw.Where(item => item.Overlap > 99).Take(10)));
    }

    private static int RawOverlap(string statsJson)
    {
        using var document = System.Text.Json.JsonDocument.Parse(statsJson);
        return document.RootElement.TryGetProperty("Overlap", out var overlap) &&
               int.TryParse(overlap.ValueKind == System.Text.Json.JsonValueKind.String ? overlap.GetString() : overlap.GetRawText(),
                   System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : 1;
    }

    private static string FindServerRoot()
    {
        foreach (var seed in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var candidate = new DirectoryInfo(seed); candidate is not null; candidate = candidate.Parent)
            {
                if (File.Exists(Path.Combine(candidate.FullName, "GodswarServer.sln")))
                {
                    return candidate.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("GodswarServer.sln not found");
    }

    // W45 (warehouse merge retest, 26 Nov): after an internal warehouse merge the client showed a stale stack in
    // bag cell 0 (the withdraw-shaped vacate ack to bag slot -1 made the client fill its first free bag cell), and
    // dropping that phantom on a warehouse stack was rejected without clearing it, so it stayed greyed and locked.
    private static void CheckWarehouseClientView()
    {
        const string potion = "[4000,,,,,,1,1,0,5,0]";
        var bag = KitBagSlots.SetSlot(KitBagSlots.SetSlot(string.Empty, 1, potion), 2, potion);
        var used = new List<int>();
        Check.Equal(0, GameClientHandler.ResolveWarehouseVacateLandingSlot(
                Godswar.Server.Application.Warehouse.WarehouseTransferOperation.InternalMove, -1, -1, bag, 1, used),
            "an internal move's vacate ack lands in the first free bag cell, which is then cleared");
        used.Add(0);
        Check.Equal(3, GameClientHandler.ResolveWarehouseVacateLandingSlot(
                Godswar.Server.Application.Warehouse.WarehouseTransferOperation.InternalMove, -1, -1, bag, 1, used),
            "a second vacated cell lands in the next free bag cell");
        Check.Equal(7, GameClientHandler.ResolveWarehouseVacateLandingSlot(
                Godswar.Server.Application.Warehouse.WarehouseTransferOperation.Withdraw, 7, 9, bag, 1, used),
            "a withdraw keeps the bag cell the receipt names");
        var full = string.Empty;
        for (var slot = 0; slot < KitBagCapacity.OpenSlots(1); slot++) full = KitBagSlots.SetSlot(full, slot, potion);
        Check.Equal(-1, GameClientHandler.ResolveWarehouseVacateLandingSlot(
                Godswar.Server.Application.Warehouse.WarehouseTransferOperation.InternalMove, -1, -1, full, 1, new List<int>()),
            "a full bag has no landing cell, so no vacate ack (never stage over a real bag item)");
        Check.Equal(24, GameClientHandler.ResolveWarehouseVacateLandingSlot(
                Godswar.Server.Application.Warehouse.WarehouseTransferOperation.InternalMove, -1, -1, full, 2, new List<int>()),
            "with page 1 full, the first free cell is page 2 cell 0 (slot 24)");

        Godswar.Server.Application.Warehouse.WarehouseTransferIntent Deposit(int bagSlot) => new(
            Godswar.Server.Application.Warehouse.WarehouseTransferOperation.Deposit, 0, bagSlot, -1, 0,
            Godswar.Server.Application.Warehouse.WarehouseStorageType.Normal);
        Check.Equal(0, GameClientHandler.ResolveStaleWarehouseDepositSource(Deposit(0), bag, 1),
            "a rejected deposit from a bag cell the server holds empty clears the client's stale icon");
        Check.Equal(-1, GameClientHandler.ResolveStaleWarehouseDepositSource(Deposit(1), bag, 1),
            "a rejected deposit from a real stack leaves it alone");
        Check.Equal(-1, GameClientHandler.ResolveStaleWarehouseDepositSource(
                Deposit(0) with { Operation = Godswar.Server.Application.Warehouse.WarehouseTransferOperation.Withdraw }, bag, 1),
            "only a deposit names a bag source");
        Check.Equal(-1, GameClientHandler.ResolveStaleWarehouseDepositSource(Deposit(30), bag, 1),
            "a cell on a locked bag page is never cleared");

        var root = FindServerRoot();
        var results = File.ReadAllText(Path.Combine(root, "src", "Godswar.Server", "Game",
            "GameClientHandler.WarehouseTransfer.Results.cs")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Check.True(results.Contains("if (intent.Operation == WarehouseTransferOperation.InternalMove)\n                {\n                    landingSlots.Add(resolvedKitBagSlot);",
                StringComparison.Ordinal),
            "only an internal move's staging cell is cleared (a withdrawal's ack is the real item)");
        var landing = results.IndexOf("\"WarehouseTransferLandingClear\"", StringComparison.Ordinal);
        var refresh = results.IndexOf("await SendKitBagRefreshAsync(cancellationToken);", landing > 0 ? landing : 0, StringComparison.Ordinal);
        Check.True(landing > 0 && refresh > landing,
            "the landing clear goes out before the bag refresh that follows a transfer");
        var handler = File.ReadAllText(Path.Combine(root, "src", "Godswar.Server", "Game",
            "GameClientHandler.WarehouseTransfer.cs"));
        var stale = handler.IndexOf("\"WarehouseTransferStaleSourceClear\"", StringComparison.Ordinal);
        var rejectedSnapshot = handler.IndexOf("\"WarehouseTransferRejectedSnapshot\"", StringComparison.Ordinal);
        Check.True(stale > 0 && rejectedSnapshot > stale,
            "a rejected deposit clears the stale source before the rejection snapshot");
    }
}
