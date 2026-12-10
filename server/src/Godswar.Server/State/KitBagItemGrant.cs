namespace Godswar.Server.State;

internal enum KitBagItemGrantStatus
{
    Added,
    CharacterNotFound,
    InsufficientCapacity,

    /// <summary>
    /// The character could not cover the gold cost the caller attached to the
    /// grant. Nothing was written.
    /// </summary>
    InsufficientGold
}

internal sealed record KitBagItemGrantResult(
    KitBagItemGrantStatus Status,
    GameCharacter? Character)
{
    public bool Added => Status == KitBagItemGrantStatus.Added && Character is not null;
}

internal static class KitBagItemGrantPlanner
{
    /// <summary>All 96 addressable cells. Pickers use <see cref="KitBagCapacity.OpenSlots(int)"/> (BAGS-RETAIL).</summary>
    public const int SlotCount = KitBagCapacity.TotalSlots;
    public const int MaximumQuantity = 999;

    public static bool TryAdd(
        string kitBag,
        uint itemId,
        int quantity,
        short stackCap,
        short bound,
        out string updatedKitBag,
        int openSlots) // BAGS-RETAIL: only the open bag pages take items
    {
        if (itemId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(itemId));
        }

        if (quantity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity));
        }

        if (stackCap <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stackCap));
        }

        if (bound is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(bound));
        }

        // ITEM-STACKS: never a stack above 99; top up only rows that are the same stack (ItemStackRule).
        stackCap = ItemStackRule.ClampCap(stackCap);
        var fresh = CompactItemEntry.Parse($"[{itemId},,,,,,1,1,{bound},1,0]");
        var slots = Enumerable.Range(0, Math.Clamp(openSlots, 0, SlotCount))
            .Select(slot => KitBagSlots.GetItem(kitBag, slot))
            .ToArray();
        long capacity = 0;
        foreach (var item in slots)
        {
            if (item.IsEmpty)
            {
                capacity += stackCap;
            }
            else if (stackCap > 1 && ItemStackRule.CanMerge(item, fresh))
            {
                capacity += Math.Max(0, stackCap - item.Stack);
            }
        }

        if (capacity < quantity)
        {
            updatedKitBag = kitBag;
            return false;
        }

        var remaining = quantity;
        updatedKitBag = kitBag;
        for (var slot = 0; slot < slots.Length && remaining > 0; slot++)
        {
            var item = slots[slot];
            if (stackCap <= 1 || !ItemStackRule.CanMerge(item, fresh) || item.Stack >= stackCap)
            {
                continue;
            }

            var added = Math.Min(remaining, stackCap - item.Stack);
            item = item with { Stack = checked((short)(item.Stack + added)) };
            updatedKitBag = KitBagSlots.SetSlot(updatedKitBag, slot, item.ToCompactString());
            remaining -= added;
        }

        for (var slot = 0; slot < slots.Length && remaining > 0; slot++)
        {
            if (!slots[slot].IsEmpty)
            {
                continue;
            }

            var stack = Math.Min(remaining, stackCap);
            var item = CompactItemEntry.Parse($"[{itemId},,,,,,1,1,{bound},{stack},0]");
            updatedKitBag = KitBagSlots.SetSlot(updatedKitBag, slot, item.ToCompactString());
            remaining -= stack;
        }

        return remaining == 0;
    }
}
