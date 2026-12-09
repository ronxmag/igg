using System.Buffers.Binary;
using Godswar.Server.Application.Rates;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Game;
using Godswar.Server.Networking;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// NPC-QUESTS-ROW (family B route a): npc.quests_row_min_build is a catalog rate seeded 0. The Altar Envoy with a quest
/// for the player (carried 653, Lv135):
/// gate 0 -> today's quest page (byte-equal);
/// gate 4108054 + client 4108054 -> menu [1, 124] (0x200), a 124 click sends the quest page, the transporter still answers;
/// gate 4108054 + client 4108052 / unknown -> today's quest page, and a 124 click is handled exactly as with the gate off.
/// With no quest (Lv120) the open is today's menu at every gate value; a 124 click then sends the plain menu.
/// </summary>
internal static partial class TransporterHandlerChecks
{
    public const string NpcQuestsRowCheckName =
        "NPC-QUESTS-ROW npc.quests_row_min_build: menu + Quests row only for admitted client builds";

    private const uint QuestsRowNewBuild = NpcQuestsRow.ExpectedClientBuild; // 4108054, client 1.5.16
    private const uint QuestsRowOldBuild = 4_108_052;                         // client 1.5.15 (live)

    public static async Task RunNpcQuestsRowAsync()
    {
        Check.True(
            ServerRateCatalog.Definitions.SingleOrDefault(d => d.Key == NpcQuestsRow.MinimumBuildKey) is
                { DefaultValue: 0m, MinimumValue: 0m, MaximumValue: 4_294_967_295m },
            "npc.quests_row_min_build is a catalog rate seeded 0 (off), range 0..uint.MaxValue");
        using (QuestsRowGate(0m))
        {
            Check.True(!NpcQuestsRow.ClientSupports(QuestsRowNewBuild) && !NpcQuestsRow.ClientSupports(null),
                "gate 0: no client gets the Quests row");
        }
        using (QuestsRowGate(QuestsRowNewBuild))
        {
            Check.True(NpcQuestsRow.ClientSupports(QuestsRowNewBuild) && NpcQuestsRow.ClientSupports(QuestsRowNewBuild + 2),
                "gate 4108054: builds 4108054 and later get the row");
            Check.True(!NpcQuestsRow.ClientSupports(QuestsRowOldBuild) && !NpcQuestsRow.ClientSupports(null) &&
                       !NpcQuestsRow.ClientSupports(ClientBuildPolicy.StockBuild),
                "gate 4108054: 1.5.15, unknown and stock builds do not");
        }

        var endpoint = Mycenae();
        var questPage = PacketBuilder.NpcQuestDialogOpenAck(endpoint.InteractionId, endpoint.NpcKey);
        var plainMenu = PacketBuilder.NpcDialogOpenAck(endpoint.InteractionId, [TransporterProtocol.DialogIndex], endpoint.NpcKey);
        var rowMenu = PacketBuilder.NpcDialogOpenAck(
            endpoint.InteractionId, [TransporterProtocol.DialogIndex, NpcQuestsRow.QuestsFunction], endpoint.NpcKey);

        // Gate off: what a 124 click does today (the reference for the "old behaviour" cases below).
        IReadOnlyList<byte[]> todayClick;
        using (QuestsRowGate(0m))
        {
            await using var fixture = await QuestsRowFixtureAsync(endpoint, 135, QuestsRowNewBuild, withQuest: true);
            var open = await SendAsync(fixture, CreateDialogOpenPacket(endpoint.InteractionId));
            Check.True(open is [var page] && page.SequenceEqual(questPage),
                "gate 0, client 4108054: Altar Envoy with quest 653 opens the quest page (flags 3), as today");
            todayClick = await SendAsync(fixture, CreateQuestsRowClickPacket(endpoint.InteractionId));
            Check.True(!todayClick.Any(p => p.SequenceEqual(questPage) || p.SequenceEqual(rowMenu)),
                "gate 0: a 124 click is not answered with the quest page or the row menu");
        }

        using (QuestsRowGate(QuestsRowNewBuild))
        {
            await using (var fixture = await QuestsRowFixtureAsync(endpoint, 135, QuestsRowNewBuild, withQuest: true))
            {
                var open = await SendAsync(fixture, CreateDialogOpenPacket(endpoint.InteractionId));
                Check.True(open is [var menu] && menu.SequenceEqual(rowMenu),
                    "gate on, client 4108054: Altar Envoy with a quest opens its menu [1, 124] (flags 0x200)");
                var click = await SendAsync(fixture, CreateQuestsRowClickPacket(endpoint.InteractionId));
                Check.True(click is [var page] && page.SequenceEqual(questPage),
                    "gate on, client 4108054: the Quests row (124) sends the quest page");
                var reopen = await SendAsync(fixture, CreateDialogOpenPacket(endpoint.InteractionId));
                Check.True(reopen is [var again] && again.SequenceEqual(rowMenu),
                    "gate on, client 4108054: a reopen shows the menu + Quests row again");
                var transport = await SendAsync(fixture,
                    CreateActionPacket(endpoint.InteractionId, TransporterProtocol.InitialRequestSubId));
                Check.True(transport is [var destinations] &&
                    destinations.SequenceEqual(PacketBuilder.NpcFunctionActionResponse(endpoint.InteractionId,
                        TransporterProtocol.DialogIndex,
                        [.. endpoint.Menu, .. TransporterProtocol.GetExtensionMenu(endpoint.NpcKey, endpoint.InteractionId)])),
                    "gate on, client 4108054: Transmit (function 1) still answers its destination menu");

                fixture.Character.Quests.Clear(); // nothing carried, and at Lv120 nothing on offer from the Envoy
                fixture.Character.Level = 120;
                var noQuestClick = await SendAsync(fixture, CreateQuestsRowClickPacket(endpoint.InteractionId));
                Check.True(noQuestClick is [var plain] && plain.SequenceEqual(plainMenu),
                    "gate on, client 4108054: a 124 click with no quest left sends the ordinary menu [1]");
            }

            foreach (uint? build in new uint?[] { QuestsRowOldBuild, null })
            {
                await using var fixture = await QuestsRowFixtureAsync(endpoint, 135, build, withQuest: true);
                var open = await SendAsync(fixture, CreateDialogOpenPacket(endpoint.InteractionId));
                Check.True(open is [var page] && page.SequenceEqual(questPage),
                    $"gate on, client {build?.ToString() ?? "unknown"}: the quest page, as today");
                var click = await SendAsync(fixture, CreateQuestsRowClickPacket(endpoint.InteractionId));
                Check.True(click.Count == todayClick.Count && click.Zip(todayClick).All(p => p.First.SequenceEqual(p.Second)),
                    $"gate on, client {build?.ToString() ?? "unknown"}: a 124 click is handled exactly as with the gate off");
            }

            await using (var fixture = await QuestsRowFixtureAsync(endpoint, 120, QuestsRowNewBuild, withQuest: false))
            {
                var open = await SendAsync(fixture, CreateDialogOpenPacket(endpoint.InteractionId));
                Check.True(open is [var menu] && menu.SequenceEqual(plainMenu),
                    "gate on, client 4108054, no quest (Lv120): today's menu [1], no Quests row");
            }
        }
    }

    private static async Task<Fixture> QuestsRowFixtureAsync(Endpoint endpoint, int level, uint? build, bool withQuest)
    {
        var fixture = await CreateFixtureAsync(endpoint, level);
        if (withQuest)
        {
            fixture.Character.Quests.Add(new CharacterQuest { QuestId = 653 });
        }
        SetHandlerField(fixture.Handler, "_clientBuild", build);
        return fixture;
    }

    /// <summary>Sends one packet and returns only the packets it produced.</summary>
    private static async Task<IReadOnlyList<byte[]>> SendAsync(Fixture fixture, GamePacket packet)
    {
        var before = fixture.ReadPackets().Count;
        await InvokeAsync(fixture.Handler, packet);
        return [.. fixture.ReadPackets().Skip(before)];
    }

    /// <summary>The 10069 a click on function row 124 sends: dialog index 124 in both index words.</summary>
    private static GamePacket CreateQuestsRowClickPacket(uint npcId)
    {
        var packet = CreateActionPacket(npcId, TransporterProtocol.InitialRequestSubId,
            duplicateDialogIndex: NpcQuestsRow.QuestsFunction);
        var bytes = (byte[])packet.Buffer.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), NpcQuestsRow.QuestsFunction);
        return new GamePacket(bytes);
    }

    private static RateRestore QuestsRowGate(decimal minimumBuild)
    {
        var previous = ServerRates.Current;
        var values = previous.Values.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        values[NpcQuestsRow.MinimumBuildKey] = minimumBuild;
        ServerRates.Install(ServerRatesSnapshot.Create(values, previous.Revision + 1, DateTimeOffset.UtcNow,
            "npc-quests-row-check", "test"));
        return new RateRestore(previous);
    }
}
