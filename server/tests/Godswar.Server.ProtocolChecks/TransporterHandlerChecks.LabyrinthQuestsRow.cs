using System.Buffers.Binary;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Game;
using Godswar.Server.Networking;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// O53: Hera's Labyrinth Zeus' Envoy (Labyrint2_006, map 31, responder of quest 275) reuses the W66 Quests row gate
/// (npc.quests_row_min_build). With GODSWAR_HERA_LABYRINTH on and a Sparta Lv100 character carrying 275:
/// gate 0 -> today's open (flags 0x203, [97]) byte-equal;
/// gate 4108054 + client 4108054 -> menu [97, 124] (0x200); a 124 click sends the quest page; a reopen shows the row
/// again; "Return to Capital" (97) still moves the character home; a 124 click with nothing left sends [97];
/// gate 4108054 + client 4108052 / unknown -> today's open, and a 124 click is handled exactly as with the gate off;
/// no quest -> today's open (0x200, [97]) at every gate value.
/// </summary>
internal static partial class TransporterHandlerChecks
{
    public const string LabyrinthQuestsRowCheckName =
        "O53 LABYRINTH-QUESTS-ROW: Zeus' Envoy menu + Quests row for quest 275 only for admitted client builds";

    private const uint LabyrinthEnvoyId = 7861; // rig-1516 interaction id of Labyrint2_006; any id works here

    public static async Task RunLabyrinthQuestsRowAsync()
    {
        var saved = Environment.GetEnvironmentVariable(HeraLabyrinthProtocol.FeatureVariable);
        Environment.SetEnvironmentVariable(HeraLabyrinthProtocol.FeatureVariable, "1");
        try
        {
            await RunLabyrinthQuestsRowCoreAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(HeraLabyrinthProtocol.FeatureVariable, saved);
        }
    }

    private static async Task RunLabyrinthQuestsRowCoreAsync()
    {
        var envoy = new Endpoint("Labyrint2_006", "Labyrint2", LabyrinthEnvoyId, 31, []);
        var home = HeraLabyrinthProtocol.HomeFunction;
        var todayWithQuest = PacketBuilder.NpcFunctionDialogOpenAck(envoy.InteractionId,
            0x200 | QuestContentBaseline.QuestOpenFlags, PacketBuilder.PackNpcDialogIndices([home]), envoy.NpcKey);
        var todayNoQuest = PacketBuilder.NpcFunctionDialogOpenAck(envoy.InteractionId, 0x200,
            PacketBuilder.PackNpcDialogIndices([home]), envoy.NpcKey);
        var rowMenu = PacketBuilder.NpcDialogOpenAck(envoy.InteractionId, [home, NpcQuestsRow.QuestsFunction], envoy.NpcKey);
        var plainMenu = PacketBuilder.NpcDialogOpenAck(envoy.InteractionId, [home], envoy.NpcKey);
        var questPage = PacketBuilder.NpcQuestDialogOpenAck(envoy.InteractionId, envoy.NpcKey);

        Check.True(StarterQuestChain.Find(275) is { ResponderKey: "Labyrint2_006" } &&
                   StarterQuestChain.Find(1275) is { ResponderKey: "Labyrinth_006" },
            "quests 275 / 1275 are handed in at Zeus' Envoy (Labyrint2_006 / Labyrinth_006)");
        Check.True(plainMenu.SequenceEqual(todayNoQuest),
            "the no-quest-left answer [97] is byte-equal to today's Zeus' Envoy open without a quest");

        IReadOnlyList<byte[]> todayClick;
        using (QuestsRowGate(0m))
        {
            await using var fixture = await LabyrinthFixtureAsync(envoy, QuestsRowNewBuild, withQuest: true);
            var open = await SendAsync(fixture, CreateDialogOpenPacket(envoy.InteractionId));
            Check.True(open.Count > 0 && open[^1].SequenceEqual(todayWithQuest) && !open.Any(p => p.SequenceEqual(rowMenu)),
                "gate 0, client 4108054: Zeus' Envoy with quest 275 opens as today (0x203, [97])");
            todayClick = await SendAsync(fixture, CreateQuestsRowClickPacket(envoy.InteractionId));
            Check.True(!todayClick.Any(p => p.SequenceEqual(questPage) || p.SequenceEqual(rowMenu)),
                "gate 0: a 124 click at Zeus' Envoy is not answered with the quest page or the row menu");
        }

        using (QuestsRowGate(QuestsRowNewBuild))
        {
            await using (var fixture = await LabyrinthFixtureAsync(envoy, QuestsRowNewBuild, withQuest: true))
            {
                var open = await SendAsync(fixture, CreateDialogOpenPacket(envoy.InteractionId));
                Check.True(open.Count > 0 && open[^1].SequenceEqual(rowMenu) && !open.Any(p => p.SequenceEqual(todayWithQuest)),
                    "gate on, client 4108054: Zeus' Envoy with quest 275 opens [97, 124] (0x200)");
                var click = await SendAsync(fixture, CreateQuestsRowClickPacket(envoy.InteractionId));
                Check.True(click is [var page] && page.SequenceEqual(questPage),
                    "gate on, client 4108054: the Quests row (124) at Zeus' Envoy sends the quest page");
                var reopen = await SendAsync(fixture, CreateDialogOpenPacket(envoy.InteractionId));
                Check.True(reopen.Count > 0 && reopen[^1].SequenceEqual(rowMenu),
                    "gate on, client 4108054: a reopen shows Return to Capital + Quests again");

                fixture.Character.Quests.Clear();
                var noQuestClick = await SendAsync(fixture, CreateQuestsRowClickPacket(envoy.InteractionId));
                Check.True(noQuestClick is [var plain] && plain.SequenceEqual(plainMenu),
                    "gate on, client 4108054: a 124 click with nothing left sends Return to Capital only");

                var sourceMap = fixture.Character.CurrentMap;
                await SendAsync(fixture, CreateFunctionClickPacket(envoy.InteractionId, home));
                Check.True(fixture.Character.CurrentMap == GameDefaults.SpartaCapitalMap && sourceMap == 31,
                    "gate on: Return to Capital (97) at Zeus' Envoy still moves a Sparta character to Sparta");
            }

            foreach (uint? build in new uint?[] { QuestsRowOldBuild, null })
            {
                await using var fixture = await LabyrinthFixtureAsync(envoy, build, withQuest: true);
                var open = await SendAsync(fixture, CreateDialogOpenPacket(envoy.InteractionId));
                Check.True(open.Count > 0 && open[^1].SequenceEqual(todayWithQuest) && !open.Any(p => p.SequenceEqual(rowMenu)),
                    $"gate on, client {build?.ToString() ?? "unknown"}: Zeus' Envoy opens as today (0x203, [97])");
                var click = await SendAsync(fixture, CreateQuestsRowClickPacket(envoy.InteractionId));
                Check.True(click.Count == todayClick.Count && click.Zip(todayClick).All(p => p.First.SequenceEqual(p.Second)),
                    $"gate on, client {build?.ToString() ?? "unknown"}: a 124 click at Zeus' Envoy is handled as with the gate off");
            }

            await using (var fixture = await LabyrinthFixtureAsync(envoy, QuestsRowNewBuild, withQuest: false))
            {
                var open = await SendAsync(fixture, CreateDialogOpenPacket(envoy.InteractionId));
                Check.True(open.Count > 0 && open[^1].SequenceEqual(todayNoQuest) && !open.Any(p => p.SequenceEqual(rowMenu)),
                    "gate on, client 4108054, no quest: Zeus' Envoy opens as today (0x200, [97]), no Quests row");
            }
        }
    }

    private static async Task<Fixture> LabyrinthFixtureAsync(Endpoint endpoint, uint? build, bool withQuest)
    {
        var fixture = await CreateFixtureAsync(endpoint, level: 100, withRoute: false);
        if (withQuest)
        {
            fixture.Character.Quests.Add(new CharacterQuest { QuestId = 275 });
        }
        SetHandlerField(fixture.Handler, "_clientBuild", build);
        return fixture;
    }

    /// <summary>The 10069 a click on function row <paramref name="function"/> sends (both index words).</summary>
    private static GamePacket CreateFunctionClickPacket(uint npcId, int function)
    {
        var packet = CreateActionPacket(npcId, TransporterProtocol.InitialRequestSubId, duplicateDialogIndex: function);
        var bytes = (byte[])packet.Buffer.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), function);
        return new GamePacket(bytes);
    }
}
