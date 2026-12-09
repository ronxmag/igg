using System.Globalization;
using System.Text.Json;

namespace Godswar.Server.State;

/// <summary>
/// ITEM-STACKS (the admin, 25 Nov: "I stacked a few then opened the stack and the items unsorted into singles again"):
/// the one rule for when two item rows are the same stack. The bag move, the shared grant planner, the /give
/// top-up, the warehouse transfer and the release data step all use it, so a row one path writes can always be
/// merged by the others.
///
/// Retail rule (2008 GameServer GameCore/Bag.cpp, Bag::Move): two cells merge when they hold the same template
/// with Overlap &gt; 1 and the same binding; the target fills up to Overlap and the source keeps the remainder.
/// Anything else swaps. A bound and an unbound stack therefore never merge, so a bound item can never become
/// tradeable by stacking.
///
/// On top of the retail rule the rows must not differ in anything that is real item state (appended attributes,
/// holy sockets, item experience, expiry, a linked sealed pet). Quality and grade are NOT compared: every
/// template with Overlap &gt; 1 is a "consume item", nothing reads quality or grade of a stackable item, and
/// different grant paths write different defaults for the same potion (starter kit 0/10, shops and packs 1/1).
/// </summary>
internal static class ItemStackRule
{
    /// <summary>the admin's hard rule: no stack above 99 anywhere.</summary>
    public const short MaximumStack = 99;

    /// <summary>
    /// The character_items columns that never decide whether two rows are one stack. Used by the SQL form of the
    /// rule: <c>(to_jsonb(a) - IgnoredColumns) = (to_jsonb(b) - IgnoredColumns)</c>. A column added later is
    /// compared automatically, so a new kind of item state blocks merging until someone decides otherwise.
    /// </summary>
    public const string SqlIgnoredColumns =
        "ARRAY['id','slot_index','stack','created_at','updated_at','item_quality','item_grade']::text[]";

    /// <summary>The template's stack cap from its Overlap, clamped to 1..99. Missing or unreadable = 1.</summary>
    public static short ReadCap(string? statsJson)
    {
        if (string.IsNullOrWhiteSpace(statsJson))
        {
            return 1;
        }

        try
        {
            using var document = JsonDocument.Parse(statsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("Overlap", out var overlap) &&
                int.TryParse(
                    overlap.ValueKind == JsonValueKind.String ? overlap.GetString() : overlap.GetRawText(),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var value))
            {
                return ClampCap(value);
            }
        }
        catch (JsonException)
        {
        }

        return 1;
    }

    public static short ClampCap(int overlap) => (short)Math.Clamp(overlap, 1, MaximumStack);

    /// <summary>Whether two compact entries are the same stack (ignoring the counts). See the class summary.</summary>
    public static bool CanMerge(CompactItemEntry first, CompactItemEntry second) =>
        !first.IsEmpty &&
        first.Id == second.Id &&
        first.Bound == second.Bound &&
        first.LinkedSealedPetId == 0 &&
        second.LinkedSealedPetId == 0 &&
        Identity(first) == Identity(second);

    /// <summary>
    /// Merges <paramref name="source"/> onto <paramref name="target"/> as Bag::Move does: the target fills up to
    /// <paramref name="cap"/>, the source keeps the remainder (an empty entry when everything fitted). Returns
    /// false (and changes nothing) when the two are not one stack or the cap is 1.
    /// </summary>
    public static bool TryMerge(
        CompactItemEntry source,
        CompactItemEntry target,
        short cap,
        out CompactItemEntry sourceAfter,
        out CompactItemEntry targetAfter)
    {
        sourceAfter = source;
        targetAfter = target;
        cap = ClampCap(cap);
        if (cap <= 1 || !CanMerge(source, target) || source.Stack < 1 || target.Stack < 1)
        {
            return false;
        }

        var total = source.Stack + target.Stack;
        var targetStack = Math.Min(total, (int)cap);
        targetStack = Math.Max(targetStack, target.Stack); // an over-cap target is never lowered by a merge
        var moved = targetStack - target.Stack;
        targetAfter = target with { Stack = checked((short)targetStack) };
        sourceAfter = source.Stack - moved <= 0
            ? default
            : source with { Stack = checked((short)(source.Stack - moved)) };
        return true;
    }

    private static CompactItemEntry Identity(CompactItemEntry entry) =>
        entry with { Stack = 1, Quality = 1, Grade = 1, LinkedSealedPetId = 0 };
}
