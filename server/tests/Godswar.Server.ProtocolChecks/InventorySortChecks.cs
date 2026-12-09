using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

internal static class InventorySortChecks
{
    public const string CheckName = "Bag sort plans whole-record swaps, keeps every item and is idempotent";

    public static Task RunAsync()
    {
        CheckCommandParsing();
        CheckPlannerProperties();
        CheckWholeRecordsAndIdenticalItems();
        CheckEqualItemsKeepTheirOrder();
        CheckDefaultOrderOnRealItems();
        CheckStackMerges(); // W52 od1
        return Task.CompletedTask;
    }

    private static void CheckCommandParsing()
    {
        foreach (var (text, expected) in new (string, InventorySortTarget)[]
        {
            ("/sort", InventorySortTarget.Bag), ("/sortbag", InventorySortTarget.Bag), ("/sort bag", InventorySortTarget.Bag),
            ("  /SORT  ", InventorySortTarget.Bag), ("/sortwh", InventorySortTarget.Warehouse),
            ("/sort wh", InventorySortTarget.Warehouse), ("/sort warehouse", InventorySortTarget.Warehouse),
            ("/sortwarehouse", InventorySortTarget.Warehouse)
        })
        {
            Check.True(InventorySortCommand.TryParse(text, out var target) && target == expected, $"'{text}' is the {expected} sort");
        }

        // The client sends "Name:text"; a sort must be recognised behind the speaker prefix and nowhere else.
        foreach (var (line, expected) in new (string, InventorySortTarget)[]
        {
            ("Tester1:/sort", InventorySortTarget.Bag), ("Tester1: /sortwh", InventorySortTarget.Warehouse),
            ("/sort", InventorySortTarget.Bag), ("<Tester1>/sort bag", InventorySortTarget.Bag)
        })
        {
            Check.True(InventorySortCommand.TryParseChatLine(line, out var t) && t == expected, $"chat line '{line}' is the {expected} sort");
        }

        foreach (var line in new[] { "Tester1:sort", "Tester1:hello /sort", "Tester1:/sorted", "Test er1:/sort", ":/sort", "" })
        {
            Check.True(!InventorySortCommand.TryParseChatLine(line, out _), $"chat line '{line}' stays ordinary chat");
        }

        foreach (var text in new[] { "", "   ", "sort", "/sorted", "/sort all", "/sort bag now", "/sort wh bag", "/sortbags", "hello /sort", "/sor" })
        {
            Check.True(!InventorySortCommand.TryParse(text, out _), $"'{text}' is not a sort command and stays ordinary chat");
        }
    }

    private static void CheckPlannerProperties()
    {
        // Item ids stand in for "type": the order compares id, then better quality, then better grade.
        Comparison<CompactItemEntry> byId = (a, b) =>
        {
            var c = a.Id.CompareTo(b.Id);
            return c != 0 ? c : b.Quality.CompareTo(a.Quality);
        };
        var random = new Random(20261105);
        var pool = new[] { "[]", "[]", "[]", "[4030,,,,,,0,20,1,1,0]", "[4000,,,,,,0,20,1,1,0]", "[4000,,,,,,5,20,1,1,0]", "[1000,1,2,,,,3,10,0,1,0]",
            "[2900,,,,,,1,1,1,1,0]", "[2900,,,,,,1,1,1,1,0]", "[7,,,,,,0,1,0,1,0]" };
        for (var round = 0; round < 300; round++)
        {
            var entries = Enumerable.Range(0, 96).Select(_ => pool[random.Next(pool.Length)]).ToArray();
            var swaps = InventorySortPlanner.PlanSwaps(entries, byId);
            var sorted = InventorySortPlanner.Apply(entries, swaps);

            Check.True(swaps.Count <= entries.Length - 1, "at most count-1 swaps");
            // Replay the plan one swap at a time, as the server does: each swap names two different slots, the source
            // holds an item at that moment, and the two records differ (otherwise nothing would move).
            var replay = entries.ToArray();
            foreach (var swap in swaps)
            {
                Check.True(swap.Source != swap.Destination, "a swap names two different slots");
                Check.True(!CompactItemEntry.Parse(replay[swap.Source]).IsEmpty, "the source of every swap holds an item at that moment");
                Check.True(replay[swap.Source] != replay[swap.Destination], "a swap never exchanges identical records");
                (replay[swap.Source], replay[swap.Destination]) = (replay[swap.Destination], replay[swap.Source]);
            }

            Check.Equal(string.Join("|", sorted), string.Join("|", replay), "Apply and a step-by-step replay agree");
            Check.Equal(string.Join("|", entries.OrderBy(e => e, StringComparer.Ordinal)), string.Join("|", sorted.OrderBy(e => e, StringComparer.Ordinal)),
                "no item is created, lost or altered by a sort");

            var parsed = sorted.Select(CompactItemEntry.Parse).ToArray();
            var firstEmpty = Array.FindIndex(parsed, e => e.IsEmpty);
            Check.True(firstEmpty < 0 || parsed.Skip(firstEmpty).All(e => e.IsEmpty), "empty slots are last");
            var items = parsed.Where(e => !e.IsEmpty).ToArray();
            for (var i = 1; i < items.Length; i++)
            {
                Check.True(byId(items[i - 1], items[i]) <= 0, "items are in order");
            }

            Check.Equal(0, InventorySortPlanner.PlanSwaps(sorted, byId).Count, "sorting a sorted bag plans nothing (idempotent)");
            Check.Equal(string.Join("|", swaps.Select(s => $"{s.Source}>{s.Destination}")),
                string.Join("|", InventorySortPlanner.PlanSwaps(entries, byId).Select(s => $"{s.Source}>{s.Destination}")), "planning is deterministic");
        }
    }

    private static void CheckWholeRecordsAndIdenticalItems()
    {
        // A forged, socketed, bound item: every field after the id must survive byte for byte.
        const string rich = "[1000,13,27,,,,7,19,1,1,5000,0,4,3,,,,2,9,4,8,3]";
        var entries = new[] { "[]", "[4000,,,,,,0,20,1,1,0]", "[]", rich, "[4000,,,,,,0,20,1,1,0]" };
        Comparison<CompactItemEntry> byId = (a, b) => a.Id.CompareTo(b.Id);
        var swaps = InventorySortPlanner.PlanSwaps(entries, byId);
        var sorted = InventorySortPlanner.Apply(entries, swaps);
        Check.Equal(rich, sorted[0], "the forged, socketed item moved to the front with every field intact");
        Check.True(sorted.Contains(rich) && sorted.Count(e => e == "[4000,,,,,,0,20,1,1,0]") == 2, "both identical stacks kept");
        Check.True(swaps.All(swap => entries[swap.Source] != entries[swap.Destination]), "identical records are never swapped");

        // Two empty slots, even if written differently, are never exchanged.
        var empties = new[] { "[]", " ", "[0]", "[4000,,,,,,0,20,1,1,0]" };
        var emptySwaps = InventorySortPlanner.PlanSwaps(empties, byId);
        Check.Equal(1, emptySwaps.Count, "only the item moves; empties are not shuffled among themselves");
        Check.True(!CompactItemEntry.Parse(empties[emptySwaps[0].Source]).IsEmpty, "a swap into an empty slot is oriented from the item");
    }


    private static void CheckEqualItemsKeepTheirOrder()
    {
        // 96 records over three ids, all equal in rank within an id, each made distinct by its Exp field (the slot number).
        // A stable sort keeps the records of one id in slot order; an unstable one would shuffle them.
        Comparison<CompactItemEntry> byId = (a, b) => a.Id.CompareTo(b.Id);
        var ids = new uint[] { 4030, 4000, 2900 };
        var entries = Enumerable.Range(0, 96).Select(slot => $"[{ids[slot * 7 % 3]},,,,,,0,1,0,1,{slot}]").ToArray();
        var sorted = InventorySortPlanner.Apply(entries, InventorySortPlanner.PlanSwaps(entries, byId));
        foreach (var group in sorted.Select(CompactItemEntry.Parse).GroupBy(e => e.Id))
        {
            var exp = group.Select(e => e.Exp).ToArray();
            Check.True(exp.SequenceEqual(exp.OrderBy(x => x)), $"records of item {group.Key} keep their original relative order");
        }

        Check.Equal(0, InventorySortPlanner.PlanSwaps(sorted, byId).Count, "a stable result is already sorted");
    }

    private static void CheckDefaultOrderOnRealItems()
    {
        var catalog = TestItemContent.Catalog;
        var order = InventorySortOrder.Default(catalog);
        uint First(Func<Godswar.Server.Application.Items.ItemTemplateDefinition, bool> where) => catalog.All.Where(where).OrderBy(t => t.Id).First().Id;
        var weapon = First(t => t.Kind == "weapon");
        var armour = First(t => t.Kind == "armor");
        var potion = First(t => t.Kind == "consume item");
        string Entry(uint id, int quality = 0, int grade = 1) => $"[{id},,,,,,{quality},{grade},0,1,0]";

        var entries = new[] { Entry(potion), "[]", Entry(armour), Entry(weapon), Entry(99999999u), Entry(potion, quality: 3) };
        var sorted = InventorySortPlanner.Apply(entries, InventorySortPlanner.PlanSwaps(entries, order));
        var ids = sorted.Select(e => CompactItemEntry.Parse(e)).Where(e => !e.IsEmpty).ToArray();
        var slotOf = (uint id) => catalog.All.First(t => t.Id == id).EquipmentSlot;
        Check.True(slotOf(ids[0].Id) <= slotOf(ids[1].Id), "equipment comes first, by body slot");
        Check.Equal(potion, ids[2].Id, "consumables follow equipment");
        Check.True(ids[2].Quality > ids[3].Quality, "within one item id the better quality comes first");
        Check.Equal(99999999u, ids[4].Id, "an id the content does not know sorts last");
        Check.True(CompactItemEntry.Parse(sorted[^1]).IsEmpty, "empty slots are last");
    }

    // W52 (the admin 26 Nov, od1): the bag Sort also combines part-stacks, up to the cap (never above 99), same item + same
    // binding + same attributes only.
    private static void CheckStackMerges()
    {
        static string Stack(uint id, int stack, int bound = 0, string attribute = "") =>
            CompactItemEntry.Parse($"[{id},{attribute},,,,,1,1,{bound},{stack},0]").ToCompactString();
        static string Norm(string entry) => CompactItemEntry.Parse(entry).ToCompactString();
        static short Cap99(CompactItemEntry entry) => entry.Id == 7000 ? (short)1 : (short)99;

        static string[] Run(string[] entries, out int merges)
        {
            var plan = InventorySortPlanner.PlanMerges(entries, Cap99);
            merges = plan.Count;
            var state = entries.Select(CompactItemEntry.Parse).ToArray();
            foreach (var merge in plan)
            {
                Check.True(ItemStackRule.TryMerge(state[merge.Source], state[merge.Destination], 99, out var sourceAfter, out var targetAfter),
                    "every planned step is a real merge");
                state[merge.Source] = sourceAfter;
                state[merge.Destination] = targetAfter;
            }
            return [.. state.Select(static e => Norm(e.ToCompactString()))];
        }

        var forty30 = Run([Stack(5000, 40), "[]", Stack(5000, 30)], out var m1);
        Check.True(m1 == 1 && forty30.Count(e => e != "[]") == 1 && forty30.Contains(Stack(5000, 70)), "40 + 30 become one stack of 70");

        var seventy50 = Run([Stack(5000, 70), Stack(5000, 50)], out var m2);
        Check.True(m2 == 1 && seventy50.Contains(Stack(5000, 99)) && seventy50.Contains(Stack(5000, 21)),
            "70 + 50 become 99 + 21: a stack never goes above 99");

        var three = Run([Stack(5000, 40), Stack(5000, 40), Stack(5000, 40)], out var m3);
        Check.True(m3 == 2 && three.Where(e => e != "[]").Select(e => CompactItemEntry.Parse(e).Stack).OrderBy(x => x).Select(x => (int)x).ToArray() is [21, 99],
            "40 + 40 + 40 become 99 + 21 (nothing lost)");

        var bound = Run([Stack(5000, 30), Stack(5000, 30, bound: 1)], out var m4);
        Check.True(m4 == 0 && bound.SequenceEqual([Stack(5000, 30), Stack(5000, 30, bound: 1)]), "a bound and an unbound stack never combine");

        var attrs = Run([Stack(5000, 30), Stack(5000, 30, attribute: "11")], out var m5);
        Check.True(m5 == 0, "stacks with different attributes never combine");

        var singles = Run([Stack(7000, 1), Stack(7000, 1)], out var m6);
        Check.True(m6 == 0 && singles.Length == 2, "an item that does not stack (cap 1) is left alone");

        var full = Run([Stack(5000, 99), Stack(5000, 5)], out var m7);
        Check.True(m7 == 0, "a full stack takes nothing and nothing moves");

        var different = Run([Stack(5000, 30), Stack(5001, 30)], out var m8);
        Check.True(m8 == 0, "different items never combine");

        var again = InventorySortPlanner.PlanMerges(three, Cap99);
        Check.True(again.Count == 0, "running the combine again plans nothing (idempotent)");
        var total = three.Sum(e => CompactItemEntry.Parse(e).IsEmpty ? 0 : CompactItemEntry.Parse(e).Stack);
        Check.Equal(120, total, "the item count is conserved");
        Check.True(Enumerable.Range(0, 2).All(i => ItemStackRule.MaximumStack == 99), "the hard cap is 99");
        _ = (attrs, different);
    }
}
