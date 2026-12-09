using System.Buffers.Binary;
using Godswar.Server.Application.Characters;
using Godswar.Server.Game;
using Godswar.Server.Infrastructure.Trade;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// BAGS-RETAIL (the admin 2026-11-25, console eo7): 1 bag page for new characters, a Parcel Stone opens the next one up
// to 4, existing characters keep 4. The open-cells helper, the Parcel Stone rule, the pickers that take the open
// count, the 10033 bag-count field, the snapshot load and the two migrations.
internal static class BagsRetailChecks
{
    public const string CheckName = "BAGS-RETAIL open bag pages, Parcel Stone rule and bag count";

    public static Task RunAsync()
    {
        CheckOpenCells();
        CheckParcelStoneRule();
        CheckPickers();
        CheckBagPacketCount();
        CheckSnapshotLoad();
        CheckMigrations();
        CheckRequiredOpenSlots();
        ClassSuitConversionPlannerChecks.CheckReverseRefundStaysOnOpenPages(); // review 2
        CheckPredictedRewardCells(); // review 3
        CheckOpenSlotReadsPrecedeReaders();
        return Task.CompletedTask;
    }

    // Review 3: the client-side "where the reward appears" cell of Faction Crier and Online Award never names a
    // locked page. A full first page whose reward only tops up stacks has no open cell to predict.
    private static void CheckPredictedRewardCells()
    {
        var full = string.Empty;
        for (var slot = 0; slot < KitBagCapacity.SlotsPerPage; slot++)
        {
            full = KitBagSlots.SetSlot(full, slot, "[4000,,,,,,1,1,1,50,0]");
        }

        Check.Equal(-1, GameClientHandler.GetFactionCrierAcquisitionScratchSlot(full, full, 24),
            "Faction Crier predicts no cell on a full 1-page bag");
        Check.Equal(24, GameClientHandler.GetFactionCrierAcquisitionScratchSlot(full, full, 48),
            "Faction Crier predicts cell 24 once page 2 is open");
        Check.Equal(-1, GameClientHandler.GetOnlineAwardAcquisitionScratchSlot(full, full, 24),
            "Online Award predicts no cell on a full 1-page bag");
        Check.Throws<ArgumentException>(() => GameClientHandler.GetOnlineAwardAcquisitionScratchSlot(full, full),
            "the Online Award prediction needs the open cell count");
    }

    private static void CheckRequiredOpenSlots()
    {
        Check.Throws<ArgumentException>(() => KitBagCapacity.RequireGiven(KitBagCapacity.NotGiven, "openSlots"),
            "a picker that was not told the open cell count refuses to plan");
        Check.Equal(24, KitBagCapacity.RequireGiven(24, "openSlots"), "a given open cell count passes through");
        Check.Throws<ArgumentException>(() => GameClientHandler.GetPetCaptureAcquisitionScratchSlot(
                GameDefaults.EmptyKitBag, 0, out _),
            "the pet capture scratch cell needs the open cell count");
        var sql = KitBagCapacity.OpenSlotsSql("@c");
        Check.True(sql.Contains("COALESCE(cb_bags.bag_num, 4)", StringComparison.Ordinal) &&
            sql.EndsWith(", 96)", StringComparison.Ordinal),
            "a missing row or NULL bag_num counts as 4 pages in SQL, as in the trigger");
    }

    // Review round 1 blocker: ReadOpenSlotsAsync ran while a bag reader on the same connection was still open
    // ("A command is already in progress"). Npgsql runs one command at a time, so in any method a method-level
    // `await using var x = await ...ExecuteReaderAsync` (alive to the end of the method) must come after it.
    private static void CheckOpenSlotReadsPrecedeReaders()
    {
        var source = FindServerSource();
        var offenders = new List<string>();
        var files = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
        {
            var lines = File.ReadAllLines(file);
            if (!lines.Any(static line => line.Contains("ReadOpenSlotsAsync(", StringComparison.Ordinal)))
            {
                continue;
            }

            files++;
            var openReader = -1;
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                if (line.StartsWith("    ", StringComparison.Ordinal) && !line.StartsWith("     ", StringComparison.Ordinal) &&
                    line.Contains('(') && !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                {
                    openReader = -1; // a new member at class level
                }

                if (line.StartsWith("        await using var ", StringComparison.Ordinal) &&
                    (line.Contains("ExecuteReaderAsync", StringComparison.Ordinal) ||
                     index + 1 < lines.Length && lines[index + 1].Contains("ExecuteReaderAsync", StringComparison.Ordinal)))
                {
                    openReader = index;
                }

                if (openReader >= 0 && line.Contains("ReadOpenSlotsAsync(", StringComparison.Ordinal) &&
                    !line.Contains("static async", StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetFileName(file)}:{index + 1} (reader at {openReader + 1})");
                }
            }
        }

        Check.True(files >= 20, $"the source scan found the open-slot reads ({files} files)");
        Check.Equal(string.Empty, string.Join(", ", offenders),
            "no ReadOpenSlotsAsync while a method-level reader is open on the connection");
    }

    private static string FindServerSource()
    {
        foreach (var seed in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var candidate = new DirectoryInfo(seed); candidate is not null; candidate = candidate.Parent)
            {
                foreach (var relative in new[] { "src/Godswar.Server", "server/src/Godswar.Server" })
                {
                    var path = Path.Combine(candidate.FullName, relative);
                    if (File.Exists(Path.Combine(path, "Godswar.Server.csproj")))
                    {
                        return path;
                    }
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate src/Godswar.Server for the BAGS-RETAIL source scan.");
    }

    private static void CheckOpenCells()
    {
        Check.Equal(24, KitBagCapacity.SlotsPerPage, "a bag page has 24 cells");
        Check.Equal(96, KitBagCapacity.TotalSlots, "4 pages address 96 cells");
        Check.Equal(1, KitBagCapacity.StartingPages, "new characters start with one page");
        Check.Equal(24, KitBagCapacity.OpenSlots(1), "1 page = 24 open cells");
        Check.Equal(48, KitBagCapacity.OpenSlots(2), "2 pages = 48 open cells");
        Check.Equal(72, KitBagCapacity.OpenSlots(3), "3 pages = 72 open cells");
        Check.Equal(96, KitBagCapacity.OpenSlots(4), "4 pages = 96 open cells");
        Check.Equal(24, KitBagCapacity.OpenSlots(0), "a page count below 1 is read as 1");
        Check.Equal(96, KitBagCapacity.OpenSlots(9), "a page count above 4 is read as 4");
        Check.True(KitBagCapacity.IsOpen(23, 1), "cell 23 is on the first page");
        Check.True(!KitBagCapacity.IsOpen(24, 1), "cell 24 is locked with one page");
        Check.True(KitBagCapacity.IsOpen(24, 2), "cell 24 opens with the second page");
        Check.True(!KitBagCapacity.IsOpen(-1, 4), "a negative cell is never an open bag cell");
        Check.True(!KitBagCapacity.IsOpen(96, 4), "cell 96 is never an open bag cell");
        Check.Equal(48, KitBagCapacity.OpenSlots(new GameCharacter { BagPages = 2 }), "a live character's open cells");
        Check.Equal(4, new GameCharacter().BagPages, "an in-memory character defaults to every page open");

        var occupied = new bool[96];
        KitBagCapacity.MarkLockedCellsOccupied(occupied, 24);
        Check.True(occupied.Take(24).All(static cell => !cell), "open cells stay free in an occupancy map");
        Check.True(occupied.Skip(24).All(static cell => cell), "locked cells count as taken in an occupancy map");
    }

    private static void CheckParcelStoneRule()
    {
        var pages = KitBagCapacity.StartingPages;
        foreach (var expected in new[] { 2, 3, 4 })
        {
            Check.True(KitBagCapacity.TryOpenNextPage(pages, out var next), $"a Parcel Stone opens page {expected}");
            Check.Equal(expected, next, $"page count after stone {expected - 1}");
            pages = next;
        }

        Check.True(!KitBagCapacity.TryOpenNextPage(pages, out var refused), "a fourth Parcel Stone is refused at 4 pages");
        Check.Equal(4, refused, "a refused Parcel Stone leaves 4 pages");
        Check.True(!KitBagCapacity.TryOpenNextPage(7, out var clamped) && clamped == 4,
            "a stored page count above 4 is refused as 4");
    }

    private static void CheckPickers()
    {
        // A bag whose first page is full: a grant has no room with 1 page, and lands in cell 24 with 2.
        var full = string.Empty;
        for (var slot = 0; slot < 24; slot++)
        {
            full = KitBagSlots.SetSlot(full, slot, "[4000,,,,,,1,1,1,99,0]");
        }

        Check.True(!KitBagItemGrantPlanner.TryAdd(full, 4030, 5, 99, 0, out var unchanged, openSlots: 24),
            "a grant is refused when every open cell is taken");
        Check.Equal(full, unchanged, "a refused grant changes nothing");
        Check.True(KitBagItemGrantPlanner.TryAdd(full, 4030, 5, 99, 0, out var grown, openSlots: 48),
            "the same grant fits once a second page is open");
        Check.Equal(4030u, KitBagSlots.GetItem(grown, 24).Id, "the grant lands in the first cell of page 2");
        Check.True(KitBagItemGrantPlanner.TryAdd(full, 4000, 0 + 1, 99, 1, out _, openSlots: 24) is false,
            "full 99-stacks leave no room to merge into on a full page");

        var occupied = Enumerable.Range(0, 20).ToHashSet();
        Check.Equal(4, PlayerTradeStore.FreeSlots(occupied, [], 24).Count, "trade receives only into open cells");
        Check.Equal(76, PlayerTradeStore.FreeSlots(occupied, [], openSlots: KitBagCapacity.TotalSlots).Count, "four open pages see all 96 cells");
        Check.True(PlayerTradeStore.FreeSlots(occupied, [], 24).All(static slot => slot < 24),
            "no trade cell on a locked page");

        var box = CompactItemEntry.Parse("[3994,,,,,,1,1,1,2,0]");
        Check.Equal(3, GoldBoxDialPlan.RewardSlot(full, 3, box, 24),
            "the dial never parks a reward on a locked page (falls back to the box's own cell)");
        Check.Equal(24, GoldBoxDialPlan.RewardSlot(full, 3, box, 48),
            "with two pages the dial parks in the first open empty cell");
    }

    private static void CheckBagPacketCount()
    {
        foreach (var pages in new[] { 1, 2, 3, 4 })
        {
            var character = new GameCharacter { BagPages = pages, KitBag = GameDefaults.EmptyKitBag };
            var packets = PacketBuilder.KitBagDetailPages(character);
            Check.Equal(8, packets.Length, $"pages={pages}: all four pages are still sent (two halves each)");
            foreach (var packet in packets)
            {
                Check.Equal(10033, (int)BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(2, 2)),
                    $"pages={pages}: bag detail opcode");
                Check.Equal((uint)pages, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(8, 4)),
                    $"pages={pages}: offset 8 (body 4) carries the open bag-page count");
            }
        }

        var odd = new GameCharacter { BagPages = 0, KitBag = GameDefaults.EmptyKitBag };
        Check.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(PacketBuilder.KitBagDetailPages(odd)[0].AsSpan(8, 4)),
            "a page count below 1 is sent as 1");
    }

    private static void CheckSnapshotLoad()
    {
        var valid = CharacterSnapshotContractChecks.CreateValidSnapshot();
        var character = valid.Character!;
        var onePage = valid with { Character = character with { Loadout = character.Loadout with { BagPages = 1 } } };
        CharacterSnapshotContract.Validate(onePage);
        var hydrated = CharacterLoadSnapshotHydrator.Hydrate(onePage) ??
            throw new InvalidOperationException("A one-page character snapshot did not hydrate.");
        Check.Equal(1, hydrated.Character.BagPages, "the loaded character carries bag_num");
        Check.Equal(4, character.Loadout.BagPages, "a loadout without bag_num reads as 4 pages");

        var broken = valid with { Character = character with { Loadout = character.Loadout with { BagPages = 5 } } };
        Check.Throws<CharacterSnapshotUnavailableException>(() => CharacterSnapshotContract.Validate(broken),
            "a stored page count outside 1-4 is refused at load");
    }

    private static void CheckMigrations()
    {
        var ids = PostgresSchemaMigrationCatalog.All.Select(static migration => migration.Id).ToList();
        var open = ids.IndexOf("20261125_247_bags_retail_open_existing");
        var guard = ids.IndexOf("20261125_248_bags_retail_open_page_guard");
        Check.True(open > 0 && guard == open + 1, "the open-existing migration runs right before the guard");
        var openSql = PostgresSchemaMigrationCatalog.All[open].Sql;
        Check.True(openSql.Contains("SET bag_num = 4", StringComparison.Ordinal) &&
            openSql.Contains("WHERE bag_num IS DISTINCT FROM 4", StringComparison.Ordinal),
            "existing characters get all 4 pages, idempotently");
        var guardSql = PostgresSchemaMigrationCatalog.All[guard].Sql;
        foreach (var piece in new[]
                 {
                     "character_items_kitbag_open_page_insert", "character_items_kitbag_open_page_update",
                     "NEW.slot_index BETWEEN 24 AND 95", "24 * COALESCE(pages, 4)", "character_base_bag_num_lower_guard",
                     "CHECK (bag_num BETWEEN 1 AND 4)", "DROP TRIGGER IF EXISTS"
                 })
        {
            Check.True(guardSql.Contains(piece, StringComparison.Ordinal), $"the guard migration has {piece}");
        }
    }
}
