using System.Buffers.Binary;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.Game;

// ITEM-STACKS: stack split. The 2.51 client sends MSG_BREAK_ITEM as opcode 10058 (read from GodsWar.exe 2.51: five
// senders build a 16-byte frame, 0x57dc6c is the commit): flags i16 (0 = split dialog opened, the client locks the
// cell; 1 = cancelled; 2 = split), page i16, cell i16, target page i16, target cell i16, count i16. It sends flag 2
// only for 0 < count < stack. The client's receive handler (0x4e040f) reads a 20-byte echo with the same fields from
// +8 and draws the split only for flag 2. Any other flag draws nothing (a refusal is answered with flag 1, the retail
// reply, and then the full bag, which repaints the cell). Before this the server had no 10058 handler, so a
// split did nothing. Retail rule (2008 Bag::Break): the target must be empty and the source keeps the rest.
internal sealed partial class GameClientHandler
{
    internal readonly record struct SplitStackRequest(short Flags, int SourceSlot, int TargetSlot, short Count);

    internal static bool TryReadSplitStack(ReadOnlySpan<byte> payload, out SplitStackRequest request)
    {
        request = default;
        if (payload.Length != 12)
        {
            return false;
        }

        var flags = BinaryPrimitives.ReadInt16LittleEndian(payload[..2]);
        var page = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(2, 2));
        var cell = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(4, 2));
        var targetPage = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(6, 2));
        var targetCell = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(8, 2));
        var count = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(10, 2));
        if (page is < 0 or >= 4 || cell is < 0 or >= 24)
        {
            return false;
        }

        var target = targetPage is >= 0 and < 4 && targetCell is >= 0 and < 24 ? targetPage * 24 + targetCell : -1;
        request = new(flags, page * 24 + cell, target, count);
        return true;
    }

    /// <summary>The 20-byte S2C echo: object id, then the request fields (flag 2 = split done, 1 = unlock).</summary>
    internal static byte[] SplitStackEcho(short flags, int sourceSlot, int targetSlot, short count)
    {
        var packet = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0, 2), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2, 2), Opcodes.SplitStack);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), LocalPlayerObjectId);
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(8, 2), flags);
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(10, 2), (short)(sourceSlot / 24));
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(12, 2), (short)(sourceSlot % 24));
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(14, 2), (short)(targetSlot < 0 ? -1 : targetSlot / 24));
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(16, 2), (short)(targetSlot < 0 ? -1 : targetSlot % 24));
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(18, 2), count);
        return packet;
    }

    private async Task HandleSplitStackAsync(GamePacket packet, CancellationToken cancellationToken)
    {
        if (_account is null || _character is null)
        {
            return;
        }

        if (!TryReadSplitStack(packet.Payload, out var request))
        {
            Console.WriteLine($"[stacks] split ignored: malformed 10058 len={packet.Length}");
            return;
        }

        if (request.Flags != 2)
        {
            // 0 = the client opened its count box and locked the cell, 1 = cancelled: nothing to do on the server
            // (retail only toggled its own lock flag).
            return;
        }

        var before = _character.KitBag ?? string.Empty;
        var source = KitBagSlots.GetItem(before, request.SourceSlot);
        string outcome;
        if (request.TargetSlot < 0 || request.TargetSlot == request.SourceSlot)
        {
            outcome = "no target cell";
        }
        else if (!KitBagCapacity.IsOpen(request.SourceSlot, _character.BagPages) ||
                 !KitBagCapacity.IsOpen(request.TargetSlot, _character.BagPages))
        {
            outcome = "locked bag page";
        }
        else if (request.Count < 1 || request.Count > ItemStackRule.MaximumStack)
        {
            outcome = "bad count";
        }
        else if (_session.IsSecure)
        {
            outcome = "secure transport";
        }
        else if (!AllowLegacyPlayerMutationFallback("kit_bag_item_split"))
        {
            return;
        }
        else
        {
            outcome = await RunEventsNpcAsync(
                tx => tx.SplitStackAsync(request.SourceSlot, request.TargetSlot, request.Count),
                "store unavailable",
                cancellationToken);
        }

        var done = outcome == "split";
        Console.WriteLine(
            $"[stacks] split {(done ? "done" : "refused")} character={_character.Name} item={source.Id} " +
            $"source={request.SourceSlot} x{source.Stack} target={request.TargetSlot} count={request.Count}" +
            (done ? string.Empty : $" reason={outcome}"));
        await _session.SendAsync(
            SplitStackEcho(done ? (short)2 : (short)1, request.SourceSlot, done ? request.TargetSlot : -1,
                done ? request.Count : (short)0),
            cancellationToken,
            done ? "SplitStackEcho" : "SplitStackUnlock");
        if (done)
        {
            // The source cell's count changed: the native delete ack first (detail pages do not evict a held icon),
            // then the reload sends the server's bag.
            await _session.SendAsync(
                PacketBuilder.StorageItemKitBagDelete(request.SourceSlot),
                cancellationToken,
                "SplitStackSourceClear");
        }

        await RefreshAfterEventsNpcAsync([], cancellationToken);
    }
}
