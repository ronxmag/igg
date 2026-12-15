using System.Buffers.Binary;
using System.IO.Compression;
using Godswar.Server.Application.Npc;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.Packets;

internal static partial class PacketBuilder
{
    private const int ShopCatalogHeaderBytes = 16;
    private const int ShopCatalogItemBytes = 88;

    // Explicit rows keep the compiled stock auditable. Packet framing is built
    // from these rows; only item/price and the few retained native modifiers vary.
    private readonly record struct SimpleCatalogItem(
        uint ItemId,
        uint Price,
        byte StackMarker = 1,
        byte Quality = 1,
        byte Grade = 1,
        byte Bound = 1,
        byte Caption = 0,
        int[]? Attributes = null);

    private sealed record SimpleCatalogFrame(
        byte Category,
        bool StartsNewListing,
        SimpleCatalogItem[] Items,
        int SlotCount = 16);

    private static readonly uint[] UnsupportedBoundGoldVendorItemIds =
        [4064, 4177, 4515, 10059];

    private static readonly Lazy<byte[]> BoundGoldVendorCatalog = new(
        () => BuildSimpleShopCatalog(
            capturedNpcId: 5461,
            currency: 4,
            frames:
            [
                new SimpleCatalogFrame(3, true,
                    [
                    ]),
                new SimpleCatalogFrame(3, false,
                    [
                    ]),
                new SimpleCatalogFrame(0, true,
                    [
                        new(4109, 2300, Caption: 26),
                        new(10090, 11, Caption: 26),
                        new(4113, 30, Caption: 26),
                        new(10002, 11, Caption: 26),
                        new(10003, 30, Caption: 26),
                        new(10022, 11, Caption: 26),
                        new(10023, 30, Caption: 26),
                        new(10042, 11, Caption: 26),
                        new(10043, 30, Caption: 26),
                        new(10060, 30, Caption: 26),
                        new(10099, 320, Caption: 26),
                        new(10083, 130, Caption: 26),
                        new(10100, 83, Caption: 26),
                        new(4112, 230, Caption: 26),
                        new(10102, 11, Caption: 26),
                     ],
                    SlotCount: 15),
                new SimpleCatalogFrame(0, false,
                    [
                        new(10101, 110, Caption: 26),
                        new(10106, 230, Caption: 26),
                        new(10103, 110, Caption: 26),
                        new(10104, 270, Caption: 26),
                        new(10105, 110, Caption: 26),
                        new(4060, 50, Caption: 26),
                        new(4061, 105, Caption: 26),
                        new(4062, 230, Caption: 26),
                        new(10103, 110, StackMarker: 99, Caption: 26),
                        new(4060, 50, StackMarker: 99, Caption: 26),
                        new(4061, 105, StackMarker: 99, Caption: 26),
                        new(4062, 230, StackMarker: 99, Caption: 26),
                        new(4113, 30, StackMarker: 99, Caption: 26),
                        new(10083, 130, StackMarker: 99, Caption: 26),
                        new(11013, 5100, Caption: 26),
                    ]),
                new SimpleCatalogFrame(1, false,
                    [
                        new(9030, 460, Caption: 30),
                        new(9031, 460, Caption: 30),
                        new(9040, 115, Caption: 30),
                        new(9041, 230, Caption: 30),
                        new(9042, 691, Caption: 30),
                        new(9050, 691, Caption: 30),
                        new(9051, 1460, Caption: 30),
                        new(9052, 2920, Caption: 30),
                        new(9053, 10300, Caption: 30),
                        new(9054, 15460, Caption: 30),
                    ]),
                new SimpleCatalogFrame(1, false,
                    [
                        new(9060, 230, Caption: 30),
                        new(9061, 230, Caption: 30),
                        new(9062, 230, Caption: 30),
                        new(9063, 230, Caption: 30),
                        new(9064, 230, Caption: 30),
                        new(9065, 230, Caption: 30),
                        new(9066, 230, Caption: 30),
                        new(9067, 230, Caption: 30),
                        new(9080, 230, Caption: 30),
                        new(9081, 230, Caption: 30),
                    ]),
                new SimpleCatalogFrame(1, false,
                    [
                        new(9082, 230, Caption: 30),
                        new(9083, 230, Caption: 30),
                        new(9084, 230, Caption: 30),
                        new(9085, 230, Caption: 30),
                        new(9086, 230, Caption: 30),
                        new(9087, 230, Caption: 30),
                        new(4270, 23000, Caption: 30),
                        new(4271, 98000, Caption: 30),
                    ]),
                new SimpleCatalogFrame(1, false,
                    [
                        new(4324, 35, Caption: 30),
                        new(4325, 35, Caption: 30),
                        new(4326, 35, Caption: 30),
                        new(4327, 35, Caption: 30),
                        new(4177, 1, Caption: 30),
                        new(4011, 30, StackMarker: 99, Caption: 30),
                        new(4262, 230, Caption: 30),
                        new(4263, 230, Caption: 30),
                        new(4264, 230, Caption: 30),
                        new(4265, 230, Caption: 30),
                    ]),
                new SimpleCatalogFrame(1, false,
                    [
                        new(4302, 7, Caption: 30),
                        new(4306, 7, Caption: 30),
                    ]),
                new SimpleCatalogFrame(2, false,
                    [
                        new(9014, 3152, Caption: 30),
                        new(9015, 8954, Caption: 30),
                        new(9016, 15673, Caption: 30),
                        new(3932, 230, Bound: 0, Caption: 18),
                        new(4515, 500, Bound: 0, Caption: 18),
                        new(9050, 691, StackMarker: 25, Caption: 30),
                        new(9060, 230, StackMarker: 25, Caption: 30),
                        new(9061, 230, StackMarker: 25, Caption: 30),
                        new(9062, 230, StackMarker: 25, Caption: 30),
                        new(9063, 230, StackMarker: 25, Caption: 30),
                    ]),
                new SimpleCatalogFrame(2, false,
                    [
                        new(9064, 230, StackMarker: 25, Caption: 30),
                        new(9065, 230, StackMarker: 25, Caption: 30),
                        new(9066, 230, StackMarker: 25, Caption: 30),
                        new(9067, 230, StackMarker: 25, Caption: 30),
                        new(9080, 230, StackMarker: 25, Caption: 30),
                        new(9081, 230, StackMarker: 25, Caption: 30),
                        new(9082, 230, StackMarker: 25, Caption: 30),
                        new(9083, 230, StackMarker: 25, Caption: 30),
                        new(9084, 230, StackMarker: 25, Caption: 30),
                        new(9085, 230, StackMarker: 25, Caption: 30),
                    ]),
                new SimpleCatalogFrame(2, false,
                    [
                        new(9086, 230, StackMarker: 25, Caption: 30),
                        new(9087, 230, StackMarker: 25, Caption: 30),
                        new(4064, 2300, Caption: 30),
                        new(10059, 300, Caption: 30),
                        new(9010, 23, StackMarker: 25, Caption: 30),
                        new(9011, 115, StackMarker: 25, Caption: 30),
                        new(9012, 575, StackMarker: 25, Caption: 30),
                        new(9013, 1152, StackMarker: 25, Caption: 30),
                        new(9014, 3152, StackMarker: 25, Caption: 30),
                        new(9015, 8954, StackMarker: 25, Caption: 30),
                    ]),
                new SimpleCatalogFrame(2, false,
                    [
                        new(9016, 15673, StackMarker: 25, Caption: 30),
                        new(4010, 12, StackMarker: 25, Caption: 30),
                        new(4041, 30, StackMarker: 25, Caption: 30),
                        new(9024, 2073, Caption: 30),
                    ]),
            ], excludedItemIds: UnsupportedBoundGoldVendorItemIds));

    private static readonly Lazy<byte[]> BindingGoldShopCatalog = new(
        () => BuildSimpleShopCatalog(
            capturedNpcId: 5460,
            currency: 4,
            frames:
            [
                new SimpleCatalogFrame(0, true,
                    [
                        new(4230, 12, Caption: 24),
                        new(4231, 92, Caption: 24),
                        new(4232, 413, Caption: 24),
                        new(4233, 920, Caption: 24),
                        new(4230, 12, StackMarker: 25, Caption: 24),
                        new(4231, 92, StackMarker: 25, Caption: 24),
                        new(4232, 413, StackMarker: 25, Caption: 24),
                        new(4200, 41, Caption: 24),
                        new(4201, 106, Caption: 24),
                        new(4202, 528, Caption: 24),
                        new(4210, 41, Caption: 24),
                        new(4211, 106, Caption: 24),
                        new(4212, 528, Caption: 24),
                        new(4220, 41, Caption: 24),
                        new(4221, 106, Caption: 24),
                        new(4222, 528, Caption: 24),
                    ]),
                new SimpleCatalogFrame(0, false,
                    [
                        new(9930, 573, Caption: 24),
                        new(9931, 573, Caption: 24),
                        new(9932, 573, Caption: 24),
                        new(9933, 573, Caption: 24),
                        new(9934, 573, Caption: 24),
                        new(9935, 573, Caption: 24),
                        new(9936, 573, Caption: 24),
                        new(9937, 573, Caption: 24),
                        new(9938, 573, Caption: 24),
                        new(9960, 115, Caption: 24),
                        new(9961, 1046, Caption: 24),
                        new(9962, 4589, Caption: 24),
                        new(9990, 2111, Caption: 24),
                        new(4252, 1059, Caption: 24),
                        new(9991, 500, Caption: 24),
                    ]),
                new SimpleCatalogFrame(1, true,
                    [
                        new(4530, 35, Caption: 2),
                        new(4531, 70, Caption: 2),
                        new(4503, 1500, Caption: 2),
                        new(4533, 410, Caption: 2),
                        new(4010, 12, Caption: 2),
                        new(4011, 30, Caption: 2),
                        new(4040, 12, Caption: 2),
                        new(4041, 30, Caption: 2),
                        new(4502, 69, Caption: 2),
                        new(4304, 7, Caption: 2),
                        new(4305, 7, Caption: 2),
                        new(4314, 7, Caption: 2),
                        new(4315, 7, Caption: 2),
                        new(4316, 7, Caption: 2),
                        new(4319, 15, Caption: 2),
                        new(4300, 7, Caption: 2),
                    ]),
                new SimpleCatalogFrame(1, false,
                    [
                        new(4301, 7, Caption: 2),
                        new(4311, 7, Caption: 2),
                        new(4312, 7, Caption: 2),
                        new(4317, 7, Caption: 2),
                        new(4318, 15, Caption: 2),
                        new(9010, 23, Caption: 2),
                        new(9011, 115, Caption: 2),
                        new(9012, 575, Caption: 2),
                        new(9013, 1152, Caption: 2),
                    ]),
                new SimpleCatalogFrame(1, false,
                    [
                        new(9020, 9, Caption: 2),
                        new(9021, 55, Caption: 2),
                        new(9022, 230, Caption: 2),
                        new(9023, 691, Caption: 2),
                        new(9963, 15000, Caption: 2),
                        new(11000, 590, Caption: 2),
                        new(11000, 590, StackMarker: 99, Caption: 2),
                    ]),
                new SimpleCatalogFrame(2, true,
                    [
                        new(8000, 59, Caption: 22),
                        new(8100, 219, Caption: 22),
                        new(8010, 59, Caption: 22),
                        new(8110, 219, Caption: 22),
                        new(8070, 59, Caption: 22),
                        new(8120, 219, Caption: 22),
                        new(8137, 89, Caption: 22),
                        new(8138, 269, Caption: 22),
                        new(8147, 89, Caption: 22),
                        new(8148, 269, Caption: 22),
                        new(8020, 89, Caption: 22),
                        new(8027, 269, Caption: 22),
                        new(8030, 89, Caption: 22),
                        new(8037, 269, Caption: 22),
                        new(3949, 50, Caption: 22),
                        new(3942, 105, Caption: 22),
                    ]),
                new SimpleCatalogFrame(2, false,
                    [
                        new(3950, 230, Caption: 22),
                        new(3939, 50, Caption: 22),
                        new(3940, 105, Caption: 22),
                        new(3941, 230, Caption: 22),
                        new(8220, 2300, Caption: 22),
                        new(8250, 2300, Caption: 22),
                    ]),
                new SimpleCatalogFrame(3, true,
                    [
                        new(5001, 2300, Caption: 25),
                        new(5013, 2300, Caption: 25),
                        new(5021, 2300, Caption: 25),
                        new(5040, 2300, Caption: 25),
                        new(5201, 2300, Caption: 25),
                        new(5213, 2300, Caption: 25),
                        new(5221, 2300, Caption: 25),
                        new(5229, 2300, Caption: 25),
                        new(5401, 2300, Caption: 25),
                        new(5413, 2300, Caption: 25),
                        new(5421, 2300, Caption: 25),
                        new(5440, 2300, Caption: 25),
                        new(5624, 2300, Caption: 25),
                        new(5636, 2300, Caption: 25),
                        new(5644, 2300, Caption: 25),
                        new(5603, 2300, Caption: 25),
                    ]),
                new SimpleCatalogFrame(3, false,
                    [
                        new(5002, 3200, Caption: 25),
                        new(5022, 3200, Caption: 25),
                        new(5030, 3200, Caption: 25),
                        new(5035, 3200, Caption: 25),
                        new(5202, 3200, Caption: 25),
                        new(5205, 2300, Caption: 25),
                        new(5238, 3200, Caption: 25),
                        new(5243, 3200, Caption: 25),
                        new(5402, 3200, Caption: 25),
                        new(5405, 2300, Caption: 25),
                        new(5430, 2300, Caption: 25),
                        new(5443, 2300, Caption: 25),
                        new(5613, 3200, Caption: 25),
                        new(5618, 3200, Caption: 25),
                    ]),
            ]));

    private static byte[] BuildSimpleShopCatalog(
        uint capturedNpcId,
        byte currency,
        IReadOnlyList<SimpleCatalogFrame> frames,
        uint[]? excludedItemIds = null)
    {
        const int frameCapacity = 16;
        const int capturedBalance = 100_000;
        using var output = new MemoryStream();
        foreach (var catalogFrame in frames)
        {
            var items = excludedItemIds is null
                ? catalogFrame.Items
                : catalogFrame.Items.Where(item =>
                    Array.IndexOf(excludedItemIds, item.ItemId) < 0).ToArray();
            if (catalogFrame.SlotCount is < 1 or > frameCapacity ||
                items.Length > catalogFrame.SlotCount)
            {
                throw new InvalidDataException(
                    "Simple capital shop frame exceeds its item capacity.");
            }

            var frame = new byte[ShopCatalogHeaderBytes +
                (catalogFrame.SlotCount * ShopCatalogItemBytes)];
            BinaryPrimitives.WriteUInt16LittleEndian(frame,
                checked((ushort)frame.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2),
                Opcodes.NpcShopCatalog);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4),
                capturedNpcId);
            frame[8] = catalogFrame.Category;
            frame[9] = currency;
            frame[10] = checked((byte)items.Length);
            frame[11] = catalogFrame.StartsNewListing ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(12),
                capturedBalance);

            for (var index = 0; index < items.Length; index++)
            {
                WriteSimpleShopItem(frame.AsSpan(ShopCatalogHeaderBytes +
                    (index * ShopCatalogItemBytes), ShopCatalogItemBytes), items[index]);
            }
            output.Write(frame);
        }
        return output.ToArray();
    }

    private static void WriteSimpleShopItem(
        Span<byte> record,
        SimpleCatalogItem item)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(record, item.ItemId);
        var attributes = item.Attributes ?? [-1, -1, -1, -1, -1];
        if (attributes.Length != 5)
        {
            throw new InvalidDataException(
                "Simple capital shop item must have five attribute slots.");
        }
        for (var index = 0; index < attributes.Length; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(
                record.Slice(4 + (index * sizeof(int))), attributes[index]);
        }
        record[24] = item.Quality;
        record[25] = item.Grade;
        record[26] = item.Bound;
        record[27] = item.StackMarker;
        record[64] = item.Caption;
        record[65] = 1;
        record[66] = byte.MaxValue;
        record[67] = byte.MaxValue;
        BinaryPrimitives.WriteUInt32LittleEndian(record.Slice(68), item.Price);
        BinaryPrimitives.WriteUInt32LittleEndian(record.Slice(80), 1);
    }

    public static byte[] CapitalNpcShopCatalog(
        uint npcId,
        CapitalNpcShopBalances balances,
        CapitalNpcServiceKind service)
    {
        var source = GetCapitalShopCatalogSource(service);

        var packets = (byte[])source.Clone();
        var offset = 0;
        while (offset < packets.Length)
        {
            var packetLength = BinaryPrimitives.ReadUInt16LittleEndian(
                packets.AsSpan(offset, sizeof(ushort)));
            if (packetLength < ShopCatalogHeaderBytes ||
                offset + packetLength > packets.Length)
            {
                throw new InvalidDataException(
                    "Captured capital shop catalog has an invalid frame.");
            }

            // Frame balance. The Point Exchanger charges three balances but can
            // advertise only one frame-level code, so the balance advertised for
            // a frame is the one that frame's own listings charge.
            var frameItemId = packets[offset + 10] == 0
                ? 0u
                : BinaryPrimitives.ReadUInt32LittleEndian(
                    packets.AsSpan(offset + ShopCatalogHeaderBytes, sizeof(uint)));
            if (!TryGetCapitalShopCatalogCurrency(
                    service,
                    packets[offset + 9],
                    frameItemId,
                    out var currency))
            {
                throw new InvalidDataException(
                    "Captured capital shop catalog has an invalid frame.");
            }
            BinaryPrimitives.WriteUInt32LittleEndian(
                packets.AsSpan(offset + 4, sizeof(uint)),
                npcId);
            BinaryPrimitives.WriteInt32LittleEndian(
                packets.AsSpan(offset + 12, sizeof(int)),
                Math.Max(0, balances.Get(currency)));
            offset += packetLength;
        }

        return packets;
    }

    public static bool TryResolveCapitalNpcShopOffer(
        CapitalNpcServiceKind service,
        int category,
        int listingIndex,
        uint expectedItemId,
        out CapitalShopOffer offer)
    {
        offer = default;
        if (category is < 0 or > byte.MaxValue ||
            listingIndex < 0 ||
            expectedItemId == 0 ||
            !CapitalNpcServiceProtocol.IsShop(service))
        {
            return false;
        }

        var packets = GetCapitalShopCatalogSource(service);
        var packetOffset = 0;
        // MSG_NPC_SELL carries Num as an index within the selected category,
        // not within the complete catalog stream. A category can span several
        // frames, so accumulate only records from matching-category frames.
        // Header byte 11 starts a new logical listing; continuation frames use
        // zero and append to the current listing.
        var categoryIndex = 0;
        while (packetOffset < packets.Length)
        {
            var packetLength = BinaryPrimitives.ReadUInt16LittleEndian(
                packets.AsSpan(packetOffset));
            var frameCategory = packets[packetOffset + 8];
            var itemCount = packets[packetOffset + 10];
            if (frameCategory != category)
            {
                packetOffset += packetLength;
                continue;
            }

            if (packets[packetOffset + 11] != 0)
            {
                categoryIndex = 0;
            }

            for (var itemIndex = 0;
                 itemIndex < itemCount;
                 itemIndex++, categoryIndex++)
            {
                if (categoryIndex != listingIndex)
                {
                    continue;
                }

                // Min: the captured Lelantine frame is 4 bytes short of its last record, past every field read here.
                var recordStart = packetOffset + ShopCatalogHeaderBytes + (itemIndex * ShopCatalogItemBytes);
                var record = packets.AsSpan(recordStart, Math.Min(ShopCatalogItemBytes, packets.Length - recordStart));
                if (TryGetCapitalShopCatalogCurrency(
                        service,
                        packets[packetOffset + 9],
                        expectedItemId,
                        out var currency) &&
                    TryReadCapitalShopOffer(
                        record,
                        expectedItemId,
                        currency,
                        out offer))
                {
                    return true;
                }
            }
            packetOffset += packetLength;
        }

        return false;
    }

    /// <summary>
    /// Resolves the balance a catalog listing charges.
    /// </summary>
    /// <remarks>
    /// The Point Exchanger advertises a single frame-level currency code but
    /// really charges three balances, so its listings resolve per item. Every
    /// other capital shop keeps the frame-level currency the reference server
    /// captured.
    /// </remarks>
    private static bool TryGetCapitalShopCatalogCurrency(
        CapitalNpcServiceKind service,
        byte frameCurrency,
        uint itemId,
        out CapitalNpcShopCurrency currency)
    {
        if (service == CapitalNpcServiceKind.PointExchanger &&
            CapitalNpcServiceProtocol.TryGetPointExchangerCurrency(
                itemId,
                out currency))
        {
            return true;
        }

        return CapitalNpcServiceProtocol.TryGetShopCurrency(
            frameCurrency,
            out currency);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(long Revision, CapitalNpcServiceKind Service), byte[]>
        OverriddenCapitalShopCatalogs = new();

    private static byte[] GetCapitalShopCatalogSource(CapitalNpcServiceKind service)
    {
        var snapshot = NpcContentOverrides.Current;
        return snapshot.Shops.TryGetValue(service.ToString(), out var rows)
            ? OverriddenCapitalShopCatalogs.GetOrAdd(
                (snapshot.Revision, service),
                _ => BuildOverriddenCapitalShopCatalog(GetCompiledCapitalShopCatalogSource(service), rows))
            // W3 Magic Bell: appended here so the window and the purchase lookup read the same bytes.
            : WithMagicBellListing(service, GetCompiledCapitalShopCatalogSource(service));
    }

    // Lays editor rows out in the captured frame shape: same header, per-category currency and frame capacity.
    private static byte[] BuildOverriddenCapitalShopCatalog(
        byte[] compiled,
        IReadOnlyList<NpcShopOverrideRow> rows)
    {
        var headerTemplate = compiled.AsSpan(0, ShopCatalogHeaderBytes).ToArray();
        var recordTemplate = compiled.AsSpan(ShopCatalogHeaderBytes, ShopCatalogItemBytes).ToArray();
        var frameCapacity = 1;
        var categoryCurrency = new Dictionary<byte, byte>();
        for (var offset = 0; offset < compiled.Length;
             offset += BinaryPrimitives.ReadUInt16LittleEndian(compiled.AsSpan(offset)))
        {
            frameCapacity = Math.Max(frameCapacity, compiled[offset + 10]);
            categoryCurrency.TryAdd(compiled[offset + 8], compiled[offset + 9]);
        }

        // Plain record: no attributes, sockets, EXP or holy suit.
        recordTemplate.AsSpan(4, 20).Fill(0xFF);
        recordTemplate.AsSpan(28, 24).Clear();
        using var output = new MemoryStream();
        foreach (var category in rows.GroupBy(static r => r.Category))
        {
            var first = true;
            foreach (var chunk in category.Chunk(frameCapacity))
            {
                var frameLength = ShopCatalogHeaderBytes + (chunk.Length * ShopCatalogItemBytes);
                var frame = new byte[frameLength];
                headerTemplate.CopyTo(frame, 0);
                BinaryPrimitives.WriteUInt16LittleEndian(frame, checked((ushort)frameLength));
                frame[8] = category.Key;
                frame[9] = categoryCurrency.TryGetValue(category.Key, out var currency) ? currency : headerTemplate[9];
                frame[10] = checked((byte)chunk.Length);
                frame[11] = first ? (byte)1 : (byte)0;
                first = false;
                for (var index = 0; index < chunk.Length; index++)
                {
                    var record = frame.AsSpan(ShopCatalogHeaderBytes + (index * ShopCatalogItemBytes), ShopCatalogItemBytes);
                    recordTemplate.CopyTo(record);
                    BinaryPrimitives.WriteUInt32LittleEndian(record, chunk[index].ItemId);
                    record[24] = chunk[index].Quality;
                    record[25] = chunk[index].Grade;
                    record[26] = chunk[index].Bound;
                    record[27] = chunk[index].StackMarker;
                    BinaryPrimitives.WriteUInt32LittleEndian(record.Slice(68), checked((uint)chunk[index].Price));
                }

                output.Write(frame);
            }
        }

        return output.ToArray();
    }

    /// <summary>The compiled listing of one shop, for the editor.</summary>
    public static IReadOnlyList<object> DescribeCompiledCapitalShop(CapitalNpcServiceKind service)
    {
        var compiled = GetCompiledCapitalShopCatalogSource(service);
        var rows = new List<object>();
        for (var offset = 0; offset < compiled.Length;
             offset += BinaryPrimitives.ReadUInt16LittleEndian(compiled.AsSpan(offset)))
        {
            for (var index = 0; index < compiled[offset + 10]; index++)
            {
                // The captured Lelantine frame is 4 bytes short of its last record; the fields read here are all present.
                var start = offset + ShopCatalogHeaderBytes + (index * ShopCatalogItemBytes);
                var record = compiled.AsSpan(start, Math.Min(ShopCatalogItemBytes, compiled.Length - start));
                rows.Add(new
                {
                    item = BinaryPrimitives.ReadUInt32LittleEndian(record),
                    price = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(68)),
                    category = (int)compiled[offset + 8],
                    currency = (int)compiled[offset + 9],
                    quality = (int)record[24],
                    grade = (int)record[25],
                    bound = (int)record[26],
                    stack_marker = (int)record[27]
                });
            }
        }

        return rows;
    }

    private static byte[] GetCompiledCapitalShopCatalogSource(
        CapitalNpcServiceKind service) =>
        service switch
        {
            CapitalNpcServiceKind.BoundGoldVendor =>
                BoundGoldVendorCatalog.Value,
            CapitalNpcServiceKind.BindingGoldShop =>
                BindingGoldShopCatalogWithParcelStone.Value, // GIFTCHAIN: + Parcel Stone, 2,999 B-Gold
            CapitalNpcServiceKind.PointExchanger =>
                PointExchangerShopCatalog.Value,
            CapitalNpcServiceKind.AthensWarriorEquipmentVendor or
            CapitalNpcServiceKind.AthensScholarEquipmentVendor or
            CapitalNpcServiceKind.AthensJewelryEquipmentVendor or
            CapitalNpcServiceKind.AthensArmorEquipmentVendor or
            CapitalNpcServiceKind.AthensWarriorSupplier or
            CapitalNpcServiceKind.AthensSkillMerchant or
            CapitalNpcServiceKind.AthensArmorMerchant or
            CapitalNpcServiceKind.AthensScholarSupplier or
            CapitalNpcServiceKind.AthensJewelryMerchant or
            CapitalNpcServiceKind.AthensAlchemyRecipeVendor or
            CapitalNpcServiceKind.AthensIngredientsVendor or
            CapitalNpcServiceKind.AthensForgingRecipeVendor or
            CapitalNpcServiceKind.AthensMythcraftingRecipeVendor or
            CapitalNpcServiceKind.AthensScholarshipRecipeVendor =>
                GetCapturedAthensMerchantCatalogSource(service),
            // The Sparta merchant quarter captured on 2026-09-28.
            CapitalNpcServiceKind.SpartaWarriorEquipmentMerchant or
            CapitalNpcServiceKind.SpartaScholarEquipmentMerchant or
            CapitalNpcServiceKind.SpartaSkillMerchant or
            CapitalNpcServiceKind.SpartaArmorMerchant or
            CapitalNpcServiceKind.SpartaJewelryMerchant or
            CapitalNpcServiceKind.SpartaPropsMerchant or
            CapitalNpcServiceKind.SpartaPetMerchant =>
                GetCapturedSpartaMerchantCatalogSource(service),
            _ => GetCapturedCapitalShopCatalogSource(service)
        };

    private static bool TryReadCapitalShopOffer(
        ReadOnlySpan<byte> record,
        uint expectedItemId,
        CapitalNpcShopCurrency currency,
        out CapitalShopOffer offer)
    {
        offer = default;
        var itemId = BinaryPrimitives.ReadUInt32LittleEndian(record);
        var price = BinaryPrimitives.ReadUInt32LittleEndian(
            record.Slice(68));
        var socketCount = BinaryPrimitives.ReadInt16LittleEndian(
            record.Slice(34));
        var capturedStackMarker = record[27];
        if (itemId != expectedItemId ||
            price is 0 or > int.MaxValue ||
            capturedStackMarker == 0 ||
            socketCount is < 0 or > 4)
        {
            return false;
        }

        var sockets = new (short? EffectId, short? Level, short? Value)[4];
        for (var index = 0; index < socketCount; index++)
        {
            var encoded = BinaryPrimitives.ReadInt16LittleEndian(
                record.Slice(36 + (index * 2)));
            if (encoded <= 0)
            {
                return false;
            }
            sockets[index] = (
                checked((short)(encoded / 100)),
                checked((short)((encoded % 100) + 1)),
                BinaryPrimitives.ReadInt16LittleEndian(
                    record.Slice(44 + (index * 2))));
        }

        var item = new CompactItemEntry(
            itemId,
            ReadShopAttribute(record, 4),
            ReadShopAttribute(record, 8),
            ReadShopAttribute(record, 12),
            ReadShopAttribute(record, 16),
            ReadShopAttribute(record, 20),
            record[24],
            record[25],
            record[26],
            // Offset 27 is the stack field in the shared compact-item wire
            // shape. Shop captures repeat the same item and unit price with
            // 5/99 markers, so it is listing metadata, not grant authority.
            // Persistence derives granted stacks from the request quantity
            // and the authoritative item-template stack cap.
            1,
            BinaryPrimitives.ReadInt32LittleEndian(record.Slice(28)),
            BinaryPrimitives.ReadInt16LittleEndian(record.Slice(32)),
            null,
            null,
            null,
            null,
            null,
            socketCount,
            sockets[0].EffectId,
            sockets[0].Level,
            sockets[1].EffectId,
            sockets[1].Level,
            sockets[2].EffectId,
            sockets[2].Level,
            sockets[3].EffectId,
            sockets[3].Level,
            null,
            null,
            null,
            null)
        {
            Socket1Value = sockets[0].Value,
            Socket2Value = sockets[1].Value,
            Socket3Value = sockets[2].Value,
            Socket4Value = sockets[3].Value
        };
        var candidate = new CapitalShopOffer(
            item,
            checked((int)price),
            currency);
        if (!candidate.IsValid)
        {
            return false;
        }

        offer = candidate;
        return true;
    }

    private static int? ReadShopAttribute(
        ReadOnlySpan<byte> record,
        int offset)
    {
        var value = BinaryPrimitives.ReadInt32LittleEndian(
            record.Slice(offset));
        return value == -1 ? null : value;
    }

    private static byte[] InflateCatalog(
        string compressedBase64,
        int expectedLength,
        int expectedPacketCount,
        uint expectedCapturedNpcId)
    {
        using var compressed = new MemoryStream(
            Convert.FromBase64String(compressedBase64));
        using var gzip = new GZipStream(
            compressed,
            CompressionMode.Decompress);
        using var output = new MemoryStream(expectedLength);
        gzip.CopyTo(output);
        var packets = output.ToArray();
        if (packets.Length != expectedLength)
        {
            throw new InvalidDataException(
                "Captured capital shop stream has an invalid length.");
        }

        var offset = 0;
        var packetCount = 0;
        while (offset < packets.Length)
        {
            if (offset + 16 > packets.Length)
            {
                throw new InvalidDataException(
                    "Captured capital shop stream has a truncated header.");
            }

            var packetLength = BinaryPrimitives.ReadUInt16LittleEndian(
                packets.AsSpan(offset, sizeof(ushort)));
            var opcode = BinaryPrimitives.ReadUInt16LittleEndian(
                packets.AsSpan(offset + 2, sizeof(ushort)));
            var capturedNpcId = BinaryPrimitives.ReadUInt32LittleEndian(
                packets.AsSpan(offset + 4, sizeof(uint)));
            if (packetLength < 16 ||
                offset + packetLength > packets.Length ||
                opcode != Opcodes.NpcShopCatalog ||
                capturedNpcId != expectedCapturedNpcId)
            {
                throw new InvalidDataException(
                    "Captured capital shop stream failed validation.");
            }

            packetCount++;
            offset += packetLength;
        }

        if (packetCount != expectedPacketCount)
        {
            throw new InvalidDataException(
                "Captured capital shop stream has an invalid packet count.");
        }

        return packets;
    }

    private static byte[] FilterUnsupportedCatalogItems(
        byte[] packets,
        uint[] unsupportedItemIds)
    {
        var filtered = (byte[])packets.Clone();
        var packetOffset = 0;
        while (packetOffset < packets.Length)
        {
            var packetLength = BinaryPrimitives.ReadUInt16LittleEndian(
                packets.AsSpan(packetOffset));
            var itemCount = packets[packetOffset + 10];
            var payloadBytes = packetLength - ShopCatalogHeaderBytes;
            if (payloadBytes < 0 ||
                payloadBytes % ShopCatalogItemBytes != 0 ||
                itemCount > payloadBytes / ShopCatalogItemBytes)
            {
                throw new InvalidDataException(
                    "Captured capital shop item framing is invalid.");
            }

            var retainedCount = 0;
            for (var index = 0; index < itemCount; index++)
            {
                var recordOffset =
                    packetOffset + ShopCatalogHeaderBytes +
                    (index * ShopCatalogItemBytes);
                var itemId = BinaryPrimitives.ReadUInt32LittleEndian(
                    packets.AsSpan(recordOffset));
                if (Array.IndexOf(unsupportedItemIds, itemId) < 0)
                {
                    packets.AsSpan(recordOffset, ShopCatalogItemBytes)
                        .CopyTo(filtered.AsSpan(
                            packetOffset + ShopCatalogHeaderBytes +
                            (retainedCount * ShopCatalogItemBytes)));
                    retainedCount++;
                }
            }

            filtered[packetOffset + 10] = checked((byte)retainedCount);
            filtered.AsSpan(
                    packetOffset + ShopCatalogHeaderBytes +
                    (retainedCount * ShopCatalogItemBytes),
                    payloadBytes -
                    (retainedCount * ShopCatalogItemBytes))
                .Clear();
            packetOffset += packetLength;
        }

        return filtered;
    }
}
