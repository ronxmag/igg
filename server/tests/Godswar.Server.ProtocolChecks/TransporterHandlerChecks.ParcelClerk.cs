using System.Buffers.Binary;
using Godswar.Server.Application.Mail;
using Godswar.Server.Application.Npc;
using Godswar.Server.Application.Rates;
using Godswar.Server.Game;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// MAIL-PARCEL step A: mail.parcel_clerk is a catalog rate seeded 0. At 1 a Parcel Clerk is added beside each capital
/// Postman (Athens map 1, Sparta map 0, never doubled), his window opens function 125, the page request answers page
/// 100, each 10193 drop is checked at once (bound, sealed pet, B-Gold Bag, stack above 99 refused), Send reads the four box
/// words of the click itself and answers "write your letter first" (201) with nothing placed answered 202 and a refused item 203, an item changed since its drop 204.
/// </summary>
internal static partial class TransporterHandlerChecks
{
    public const string ParcelClerkCheckName = "MAIL-PARCEL mail.parcel_clerk: Parcel Clerk boxes and checks";

    public static async Task RunParcelClerkAsync()
    {
        Check.True(ServerRateCatalog.Definitions.SingleOrDefault(d => d.Key == ParcelClerk.Key) is { DefaultValue: 0m },
            "mail.parcel_clerk is a catalog rate seeded 0");

        var athens = ParcelClerk.Spawn(1, [], on: true);
        Check.True(athens is [{ NpcKey: "Athens_145", TemplateKey: "Athens_145_Male21", MapId: 1 } a] &&
                a.ObjectId == ParcelClerk.AthensObjectId && a.InteractionId == a.ObjectId && a.X == 13f && a.Z == -169f,
            "switch 1: the Athens clerk is added to map 1 beside the Postman");
        Check.True(ParcelClerk.Spawn(0, [], on: true) is [{ NpcKey: "Sparta_145", MapId: 0 }],
            "switch 1: the Sparta clerk is added to map 0");
        Check.True(ParcelClerk.Spawn(2, [], on: true).Count == 0, "no clerk outside the capitals");
        Check.True(ParcelClerk.Spawn(1, athens, on: true).Count == 0, "an existing clerk is not doubled");
        Check.True(ParcelClerk.Spawn(1, [], on: false).Count == 0, "switch 0: no clerk");

        Check.True(ParcelClerk.Check(Item(4102, stack: 5)) == ParcelItemVerdict.Ok, "a plain stack of 5 may be posted");
        Check.True(ParcelClerk.Check(Item(4102, stack: 99)) == ParcelItemVerdict.Ok, "a stack of 99 may be posted");
        Check.True(ParcelClerk.Check(Item(4102, stack: 100)) == ParcelItemVerdict.Stack, "a stack above 99 is refused");
        Check.True(ParcelClerk.Check(Item(2001, bound: 1)) == ParcelItemVerdict.Bound, "a bound item is refused");
        Check.True(ParcelClerk.Check(Item(ParcelClerk.SealedPetItemId)) == ParcelItemVerdict.SealedPet,
            "a sealed pet is refused");
        Check.True(ParcelClerk.Check(Item(ParcelClerk.BGoldBagItemId)) == ParcelItemVerdict.BGold,
            "a B-Gold Bag is refused");
        Check.True(ParcelClerk.Check(CompactItemEntry.Empty) == ParcelItemVerdict.Empty, "an empty cell is refused");
        Check.True(ParcelClerk.Check(Item(4102), new HashSet<uint> { 4102 }) == ParcelItemVerdict.NotTradable,
            "an item player trade refuses is refused");

        // The selection context: drops are checked at once and kept as snapshots; deselects change nothing.
        var bag = string.Empty;
        for (var slot = 0; slot < 6; slot++) bag = KitBagSlots.SetSlot(bag, slot, Entry(4102 + (uint)slot, 2));
        bag = KitBagSlots.SetSlot(bag, 30, Entry(2001, 1, bound: 1));
        var context = new ParcelSelectionContext(1, 2, 7981, DateTimeOffset.UtcNow.AddMinutes(10));
        Check.True(context.Apply(Select(30), bag) is { Status: ParcelSelectionStatus.Refused, Verdict: ParcelItemVerdict.Bound },
            "a bound drop is refused at once");
        Check.True(context.Apply(Select(1), bag).Status == ParcelSelectionStatus.Placed &&
                context.TryGetDropped(1, out var dropped) && dropped.Id == 4103 && dropped.Stack == 2,
            "a good drop is placed and its snapshot kept");
        Check.True(context.Apply(Select(1, selected: false), bag).Status == ParcelSelectionStatus.Cleared &&
                context.TryGetDropped(1, out _), "a deselect (the client's clear burst before OK) keeps the snapshot");
        Check.True(ParcelBoxes.Read([-1, -1, -1, -1, -1, -1, 5, 6, 106, -1]) is [5, 6, 30],
            "box words page x 100 + cell are read as bag slots, empty boxes skipped");
        Check.True(ParcelBoxes.Read([-1, -1, -1, -1, -1, -1, 5, 5, 2400, -7]) is [5],
            "a doubled box is kept once and out-of-range words are ignored");
        Check.True(!new ParcelSelectionContext(1, 2, 7981, DateTimeOffset.UtcNow.AddMinutes(-1)).IsActiveFor(1, 2),
            "an expired selection is not active");

        // The handler: open, page, placements, Send.
        using var scope = ParcelRateScope(1m);
        var endpoint = new Endpoint("Athens_145", "Athens", ParcelClerk.AthensObjectId, 1,
            TransporterProtocol.AthensInitialMenuSubIds.ToArray());
        await using var fixture = await CreateFixtureAsync(endpoint, level: 50, withRoute: false);
        fixture.Character.KitBag = bag;
        await InvokeAsync(fixture.Handler, CreateDialogOpenPacket(endpoint.InteractionId));
        Check.True(fixture.ReadPackets().Any(p =>
                p.SequenceEqual(PacketBuilder.NpcDialogOpenAck(endpoint.InteractionId, [ParcelClerk.Function], "Athens_145"))),
            "the clerk opens with function 125");

        // mail.parcel_clerk_min_build: 0 = no gate; otherwise older or unknown builds are never shown the clerk.
        Check.True(ServerRateCatalog.Definitions.SingleOrDefault(d => d.Key == ParcelClerk.MinimumBuildKey) is
                { DefaultValue: 0m, MinimumValue: 0m, MaximumValue: 4_294_967_295m },
            "mail.parcel_clerk_min_build is a catalog rate seeded 0 (no gate), range 0..uint.MaxValue");
        Check.True(ParcelClerk.ClientSees(null) && ParcelClerk.ClientSees(4_108_056),
            "gate 0: every session sees the clerk");
        // The session's NPC tracker decides what it is sent and what it may click (TryResolveMapNpc needs IsVisible),
        // so a tracker built for a 1.5.17 session leaves the clerk unsent and unclickable.
        const System.Reflection.BindingFlags Private =
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var handlerType = typeof(GameClientHandler);
        var visibilityField = handlerType.GetField("_npcVisibility", Private)!;
        var mapNpcs = ((Dictionary<uint, NpcSpawnDefinition>)handlerType.GetField("_mapNpcsByInteractionId", Private)!
            .GetValue(fixture.Handler)!).Values.ToArray();
        var clerkObject = mapNpcs.Single(npc => ParcelClerk.IsClerk(npc.NpcKey)).ObjectId;
        WorldSectorVisibilityTracker<NpcSpawnDefinition> TrackerForThisSession()
        {
            var tracker = (WorldSectorVisibilityTracker<NpcSpawnDefinition>)handlerType
                .GetMethod("CreateNpcVisibilityTracker", Private)!.Invoke(fixture.Handler, [mapNpcs])!;
            tracker.TryCalculate(fixture.Character.PositionX, fixture.Character.PositionZ, out var delta);
            tracker.Commit(delta);
            return tracker;
        }
        var fixtureTracker = visibilityField.GetValue(fixture.Handler);
        using (ParcelRateScope(1m, minBuild: ParcelClerk.ExpectedClientBuild))
        {
            Check.True(ParcelClerk.ClientSees(4_108_058) && ParcelClerk.ClientSees(4_108_060) &&
                       !ParcelClerk.ClientSees(4_108_056) && !ParcelClerk.ClientSees(null),
                "gate 4108058: 1.5.18 and later see the clerk; 1.5.17 and unknown builds do not");
            SetHandlerField<uint?>(fixture.Handler, "_clientBuild", 4_108_056);
            var oldClient = TrackerForThisSession();
            Check.True(!oldClient.IsVisible(clerkObject), "gate 4108058: a 1.5.17 session is never sent the clerk");
            visibilityField.SetValue(fixture.Handler, oldClient);
            var openedAt = fixture.ReadPackets().Count;
            await InvokeAsync(fixture.Handler, CreateDialogOpenPacket(endpoint.InteractionId));
            Check.True(fixture.ReadPackets().Count == openedAt, "gate 4108058: a 1.5.17 session cannot open the clerk");
            SetHandlerField<uint?>(fixture.Handler, "_clientBuild", ParcelClerk.ExpectedClientBuild);
            Check.True(TrackerForThisSession().IsVisible(clerkObject), "gate 4108058: a 1.5.18 session is sent the clerk");
            SetHandlerField<uint?>(fixture.Handler, "_clientBuild", null);
            visibilityField.SetValue(fixture.Handler, fixtureTracker);
        }

        var before = fixture.ReadPackets().Count;
        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, -1));
        Check.True(fixture.ReadPackets().Skip(before).Any(p => p.SequenceEqual(
                PacketBuilder.NpcFunctionActionResponse(endpoint.InteractionId, ParcelClerk.Function, [ParcelClerk.PageSubId]))),
            "the page request answers the four-box page 100");

        before = fixture.ReadPackets().Count;
        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, ParcelClerk.SendSubId, args0: 0));
        Check.True(fixture.ReadPackets().Skip(before).Any(p => p.SequenceEqual(PacketBuilder.NpcFunctionActionResponse(
                endpoint.InteractionId, ParcelClerk.Function, [ParcelClerk.ReplyNothingPlaced]))),
            "Send with no box filled answers 202");

        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, -1));
        await InvokeAsync(fixture.Handler, SelectionPacket(1, true));
        await InvokeAsync(fixture.Handler, SelectionPacket(2, true));
        before = fixture.ReadPackets().Count;
        await InvokeAsync(fixture.Handler, SelectionPacket(1, false)); // the client's clear burst before OK
        await InvokeAsync(fixture.Handler, SelectionPacket(2, false));
        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, ParcelClerk.SendSubId, args0: 0,
            boxes: [1, 2]));
        Check.True(fixture.ReadPackets().Skip(before).Any(p => p.SequenceEqual(PacketBuilder.NpcFunctionActionResponse(
                endpoint.InteractionId, ParcelClerk.Function, [ParcelClerk.ReplyWriteLetterFirst]))),
            "Send with two good items and no letter answers 201 (step A: nothing moves)");
        Check.True(fixture.Character.KitBag == bag, "step A Send leaves the bag unchanged");

        using (ParcelRateScope(1m, letters: 0m))
        {
            await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, -1));
            await InvokeAsync(fixture.Handler, SelectionPacket(1, true));
            before = fixture.ReadPackets().Count;
            await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, ParcelClerk.SendSubId, args0: 0,
                boxes: [1]));
            Check.True(fixture.ReadPackets().Skip(before).Any(p => p.SequenceEqual(PacketBuilder.NpcFunctionActionResponse(
                    endpoint.InteractionId, ParcelClerk.Function, [ParcelClerk.ReplyMailClosed]))),
                "with mail.letters off a good Send answers 209 (mail closed), not the Write view");
        }

        using (ParcelRateScope(1m, attachments: 0m))
        {
            await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, -1));
            await InvokeAsync(fixture.Handler, SelectionPacket(1, true));
            before = fixture.ReadPackets().Count;
            await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, ParcelClerk.SendSubId, args0: 0,
                boxes: [1]));
            Check.True(fixture.ReadPackets().Skip(before).Any(p => p.SequenceEqual(PacketBuilder.NpcFunctionActionResponse(
                    endpoint.InteractionId, ParcelClerk.Function, [ParcelClerk.ReplyMailClosed]))),
                "with mail.attachments off a good Send answers 209 too (nothing can be posted)");
        }

        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, -1));
        await InvokeAsync(fixture.Handler, SelectionPacket(3, true));
        fixture.Character.KitBag = KitBagSlots.SetSlot(bag, 3, Entry(4105, 1)); // split after the drop
        before = fixture.ReadPackets().Count;
        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, ParcelClerk.SendSubId, args0: 0,
            boxes: [3]));
        Check.True(fixture.ReadPackets().Skip(before).Any(p => p.SequenceEqual(PacketBuilder.NpcFunctionActionResponse(
                endpoint.InteractionId, ParcelClerk.Function, [ParcelClerk.ReplyItemChanged]))),
            "an item changed in the bag after its drop answers 204");
        fixture.Character.KitBag = bag;

        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, -1));
        before = fixture.ReadPackets().Count;
        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, ParcelClerk.SendSubId, args0: 0,
            boxes: [4]));
        Check.True(fixture.ReadPackets().Skip(before).Any(p => p.SequenceEqual(PacketBuilder.NpcFunctionActionResponse(
                endpoint.InteractionId, ParcelClerk.Function, [ParcelClerk.ReplyItemChanged]))),
            "a box naming a cell nothing was dropped from answers 204");
        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, -1));
        before = fixture.ReadPackets().Count;
        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, 7, args0: 0, boxes: [1]));
        Check.True(fixture.ReadPackets().Count == before, "a click other than OK posts nothing and answers nothing");

        // Any NPC open (10067) ends the parcel page, so later 10193s go to the Holy Stone / enhancer handlers.
        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, -1));
        var parcelField = fixture.Handler.GetType().GetField("_parcelSelectionContext",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Check.True(parcelField.GetValue(fixture.Handler) is not null, "the page request opens a parcel selection");
        fixture.Handler.GetType().GetMethod("ClearGearEnhancerSelection",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(fixture.Handler, null);
        Check.True(parcelField.GetValue(fixture.Handler) is not null,
            "a bag change (it clears the enhancer selections) keeps the parcel page, so Send can answer 204");
        await InvokeAsync(fixture.Handler, CreateDialogOpenPacket(endpoint.InteractionId));
        Check.True(parcelField.GetValue(fixture.Handler) is null,
            "an NPC open ends the parcel selection (10193 then reaches the enhancer handlers)");

        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, -1));
        before = fixture.ReadPackets().Count;
        await InvokeAsync(fixture.Handler, ParcelAction(endpoint.InteractionId, ParcelClerk.SendSubId, args0: 0,
            boxes: [106])); // page 1 cell 6 = bag slot 30, the bound item, through the click's own box word
        Check.True(fixture.ReadPackets().Skip(before).Any(p => p.SequenceEqual(PacketBuilder.NpcFunctionActionResponse(
                endpoint.InteractionId, ParcelClerk.Function, [ParcelClerk.ReplyRefusedItem]))),
            "a bound item in a box word answers 203");
    }

    private static CompactItemEntry Item(uint id, short stack = 1, short bound = 0) =>
        CompactItemEntry.Parse(Entry(id, stack, bound));

    private static string Entry(uint id, short stack, short bound = 0) => $"[{id},,,,,,1,1,{bound},{stack}]";

    private static GearEnhancerItemSelectionPacket Select(int slot, bool selected = true) =>
        new(slot / GearEnhancerItemSelectionPacket.SlotsPerPage, slot % GearEnhancerItemSelectionPacket.SlotsPerPage,
            selected);

    private static GamePacket SelectionPacket(int slot, bool selected)
    {
        var bytes = new byte[4 + GearEnhancerItemSelectionPacket.PayloadLength];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)bytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), Opcodes.GearEnhancerItemSelection);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)(slot / 24));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)(slot % 24));
        bytes[12] = selected ? (byte)1 : (byte)0;
        return new GamePacket(bytes);
    }

    private static GamePacket ParcelAction(uint npcId, int subId, int args0 = -1, int[]? boxes = null)
    {
        var bytes = new byte[TransporterProtocol.ActionPacketBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, TransporterProtocol.ActionPacketBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), Opcodes.NpcFunctionAction);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), npcId);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), ParcelClerk.Function);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), ParcelClerk.Function);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), subId);
        for (var index = 0; index < TransporterProtocol.FunctionArgumentCount; index++)
        {
            var box = index - ParcelBoxes.FirstBoxArgument;
            var value = index == 0 ? args0 : boxes is not null && box >= 0 && box < boxes.Length ? boxes[box] : -1;
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20 + (index * sizeof(int))), value);
        }

        return new GamePacket(bytes);
    }

    private static PostmanRateRestore ParcelRateScope(decimal value, decimal letters = 1m, decimal attachments = 1m,
        decimal minBuild = 0m)
    {
        var previous = ServerRates.Current;
        var values = previous.Values.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        values[ParcelClerk.Key] = value;
        values[MailRules.Key] = letters;
        values[MailRules.AttachmentsKey] = attachments;
        values[ParcelClerk.MinimumBuildKey] = minBuild;
        ServerRates.Install(ServerRatesSnapshot.Create(values, previous.Revision + 1, DateTimeOffset.UtcNow,
            "mail-parcel-check", "test"));
        return new PostmanRateRestore(previous);
    }
}
