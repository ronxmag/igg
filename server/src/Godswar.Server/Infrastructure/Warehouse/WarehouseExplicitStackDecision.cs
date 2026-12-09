using Godswar.Server.State;

namespace Godswar.Server.Infrastructure.Warehouse;

/// <summary>
/// ITEM-STACKS: whether a warehouse drop onto an occupied cell is a merge (retail Bag::Move, the shared
/// <see cref="ItemStackRule"/>) and how much moves. Null = not one stack, or the target is already full: the caller
/// keeps its old swap.
/// </summary>
internal static class WarehouseExplicitStackDecision
{
    public static (int Moved, int SourceAfter)? Decide(
        CompactItemEntry source,
        CompactItemEntry target,
        int stackCap)
    {
        if (stackCap <= 1 ||
            source.Stack > ItemStackRule.ClampCap(stackCap) ||
            !ItemStackRule.TryMerge(source, target, ItemStackRule.ClampCap(stackCap), out var sourceAfter, out var targetAfter))
        {
            return null;
        }

        var moved = targetAfter.Stack - target.Stack;
        return moved <= 0 ? null : (moved, sourceAfter.IsEmpty ? 0 : sourceAfter.Stack);
    }
}
