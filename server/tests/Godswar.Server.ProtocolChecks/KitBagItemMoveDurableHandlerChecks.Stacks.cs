using System.Buffers.Binary;
using Godswar.Server.Application.Inventory;
using Godswar.Server.Game;
using Godswar.Server.Networking.Secure;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// ITEM-STACKS (durable move): the client projection of a durable same-item drop matches the legacy move's stackCase:
// the move ACK first, then a native delete ack for every changed cell, then the full bag, then the secure result.
internal static partial class KitBagItemMoveDurableHandlerChecks
{
    private static readonly CompactItemEntry StackSource =
        CompactItemEntry.Empty with { Id = 4_230, Quality = 1, Grade = 1, Bound = 1, Stack = 2 };

    private static readonly CompactItemEntry StackDestination = StackSource with { Stack = 3 };

    private static async Task CheckStackedMergeProjectionAsync()
    {
        var receipt = StackReceipt(KitBagItemMoveResultStatus.Stacked, StackSource, StackDestination);
        await using var fixture = CreateFixture(
            KitBagItemMoveExecutionResult.ReplayNotFound(),
            KitBagItemMoveExecutionResult.Committed(receipt),
            liveSource: StackSource,
            liveDestination: StackDestination,
            persistedSource: CompactItemEntry.Empty,
            persistedDestination: StackDestination with { Stack = 5 });

        await InvokeMoveAsync(fixture.Handler, OperationId);

        Check.Equal(
            StackDestination with { Stack = 5 },
            KitBagSlots.GetItem(fixture.LiveCharacter.KitBag, DestinationSlot),
            "a durable merge reloads the merged destination");
        Check.True(
            KitBagSlots.GetItem(fixture.LiveCharacter.KitBag, SourceSlot).IsEmpty,
            "a durable full merge reloads an empty source");
        AssertStackCaseSequence(fixture, receipt, "durable merge");
    }

    private static async Task CheckSameItemSwapProjectionAsync()
    {
        // The bound/unbound pair stays a swap; the client may already show its own merge.
        var unbound = StackDestination with { Bound = 0 };
        var receipt = StackReceipt(KitBagItemMoveResultStatus.Swapped, StackSource, unbound);
        await using var fixture = CreateFixture(
            KitBagItemMoveExecutionResult.ReplayNotFound(),
            KitBagItemMoveExecutionResult.Committed(receipt),
            liveSource: StackSource,
            liveDestination: unbound,
            persistedSource: unbound,
            persistedDestination: StackSource);

        await InvokeMoveAsync(fixture.Handler, OperationId);
        AssertStackCaseSequence(fixture, receipt, "durable same-item swap");
        Check.True(!GameClientHandler.IsDurableStackCase(CreateReceipt(KitBagItemMoveResultStatus.Swapped)),
            "a swap of two different items keeps the old projection (no delete acks)");
    }

    private static async Task CheckTargetFullProjectionAsync()
    {
        var full = StackDestination with { Stack = 99 };
        var receipt = new KitBagItemMoveExecutionReceipt(
            19,
            SourceSlot,
            DestinationSlot,
            KitBagItemMoveResultStatus.TargetFull,
            StackSource.ToCompactString(),
            full.ToCompactString(),
            StackSource.ToCompactString(),
            full.ToCompactString(),
            13,
            "audit:kit-bag-move:handler-check",
            null);
        await using (var fixture = CreateFixture(
            KitBagItemMoveExecutionResult.ReplayNotFound(),
            KitBagItemMoveExecutionResult.TerminalRejected(receipt),
            liveSource: StackSource,
            liveDestination: full,
            persistedSource: StackSource,
            persistedDestination: full))
        {
            await InvokeMoveAsync(fixture.Handler, OperationId);
            var packets = fixture.Transport.ReadClearLegacyPackets();
            Check.True(packets.Count > 0 && IsMoveAcknowledgement(packets[0]),
                "full target: the move ACK comes first, as the legacy move sends it");
            Check.True(!packets.Any(packet => packet.Length == 16 && ReadOpcode(packet) == 0x2744 &&
                                              BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(12, 2)) == ushort.MaxValue),
                "full target: no cell changed, so no delete ack");
            Check.True(packets.Any(packet => ReadOpcode(packet) == 0x2731), "full target: the full bag follows");
            Check.Equal(StackSource, KitBagSlots.GetItem(fixture.LiveCharacter.KitBag, SourceSlot),
                "full target: the source cell is unchanged");
            Check.Equal(full, KitBagSlots.GetItem(fixture.LiveCharacter.KitBag, DestinationSlot),
                "full target: the destination cell is unchanged");
            var result = fixture.Transport.CommandResults.Single();
            Check.True(result.Disposition == SecureLegacyCommandDisposition.Rejected,
                "full target: the secure result is a rejection (nothing applied)");
            Check.Equal((uint)KitBagItemMoveResultStatus.TargetFull, result.ResultCode, "full target: result code 7");
        }

        await using (var replay = CreateFixture(
            KitBagItemMoveExecutionResult.Duplicate(receipt),
            liveSource: StackSource,
            liveDestination: full,
            persistedSource: StackSource,
            persistedDestination: full))
        {
            await InvokeMoveAsync(replay.Handler, OperationId);
            var packets = replay.Transport.ReadClearLegacyPackets();
            Check.True(packets.All(packet => !IsMoveAcknowledgement(packet)),
                "a replayed full-target drop gets no second move ACK");
            Check.True(packets.Any(packet => ReadOpcode(packet) == 0x2731), "a replayed full-target drop gets the bag");
        }
    }

    private static void AssertStackCaseSequence(
        MoveHandlerFixture fixture,
        KitBagItemMoveExecutionReceipt receipt,
        string description)
    {
        var packets = fixture.Transport.ReadClearLegacyPackets();
        Check.True(packets.Count > 0 && IsMoveAcknowledgement(packets[0]), $"{description}: the move ACK comes first");
        var deletes = packets
            .Select((packet, index) => (packet, index))
            .Where(item => item.packet.Length == 16 && ReadOpcode(item.packet) == 0x2744 &&
                           BinaryPrimitives.ReadUInt16LittleEndian(item.packet.AsSpan(12, 2)) == ushort.MaxValue)
            .ToArray();
        var cells = deletes
            .Select(item => BinaryPrimitives.ReadUInt16LittleEndian(item.packet.AsSpan(8, 2)) * 24 +
                            BinaryPrimitives.ReadUInt16LittleEndian(item.packet.AsSpan(10, 2)))
            .OrderBy(cell => cell)
            .ToArray();
        Check.True(cells.SequenceEqual([SourceSlot, DestinationSlot]),
            $"{description}: a delete ack for each changed cell ({string.Join(",", cells)})");
        var firstDetail = packets.FindIndex(packet => ReadOpcode(packet) == 0x2731);
        Check.True(firstDetail > 0 && deletes.All(item => item.index < firstDetail),
            $"{description}: the delete acks come before the full bag");
        var result = fixture.Transport.CommandResults.Single();
        Check.True(result.Disposition == SecureLegacyCommandDisposition.Applied, $"{description}: applied");
        Check.Equal(checked((uint)receipt.Status), result.ResultCode, $"{description}: result code");
    }

    private static KitBagItemMoveExecutionReceipt StackReceipt(
        KitBagItemMoveResultStatus status,
        CompactItemEntry source,
        CompactItemEntry destination) =>
        new(
            19,
            SourceSlot,
            DestinationSlot,
            status,
            source.ToCompactString(),
            destination.ToCompactString(),
            source.ToCompactString(),
            destination.ToCompactString(),
            13,
            "audit:kit-bag-move:handler-check",
            OutboxEventId);
}
