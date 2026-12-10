using Godswar.Server.Application.Rates;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Game;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// NPC-OPEN (W62): npc.idle_description is a seeded rate; GM placements are recognised per map (family A). The Altar
/// Envoy with a quest for the player keeps the plain quest page (flags 3) at both rate values: the stock client draws
/// no quest list when flags carry 0x200 (GodsWar.exe 0x5ace90), so no combined open is sent. Its transporter menu still
/// answers a 10069 after that open.
/// </summary>
internal static partial class TransporterHandlerChecks
{
    public const string NpcIdleDescriptionCheckName = "W62 npc.idle_description: GM placement description, Envoy quest page unchanged";

    public static async Task RunNpcIdleDescriptionAsync()
    {
        Check.True(
            ServerRateCatalog.Definitions.SingleOrDefault(d => d.Key == NpcIdleDescription.Key) is { DefaultValue: 1m },
            "npc.idle_description is a catalog rate seeded 1");

        var previousGm = Godswar.Server.Application.World.GmNpcOverrideCatalog.Current;
        try
        {
            Godswar.Server.Application.World.GmNpcOverrideCatalog.Install(
                Godswar.Server.Application.World.GmNpcOverrideSnapshot.Create(
                [
                    new(1, "w62 probe giver", 6, "Mycenae_All_002", "Mycenae_All_002_yishi", null, 65_460, 529, -47f, 23.5f, 1f, true),
                    new(2, "w62 probe off", 6, "Mycenae_All_003", "Mycenae_All_003_yishi", null, 65_461, 529, -40f, 23.5f, 1f, false),
                ], []));
            Check.True(NpcIdleDescription.IsGmPlaced(6, "Mycenae_All_002"), "an enabled GM placement is recognised (A)");
            Check.True(!NpcIdleDescription.IsGmPlaced(6, "Mycenae_All_003"), "a disabled GM placement is not");
            Check.True(!NpcIdleDescription.IsGmPlaced(7, "Mycenae_All_002"), "a GM placement counts only on its own map");
            Check.True(!NpcIdleDescription.IsGmPlaced(6, "Mycenae_All_013"), "a published NPC is not a GM placement");
        }
        finally
        {
            Godswar.Server.Application.World.GmNpcOverrideCatalog.Install(previousGm);
        }

        foreach (var on in new[] { true, false })
        {
            using var scope = RateScope(on);
            var endpoint = Mycenae();
            await using var fixture = await CreateFixtureAsync(endpoint, level: 135);
            fixture.Character.Quests.Add(new CharacterQuest { QuestId = 653 });

            await InvokeAsync(fixture.Handler, CreateDialogOpenPacket(endpoint.InteractionId));
            Check.True(fixture.ReadPackets() is [var open] &&
                    open.SequenceEqual(PacketBuilder.NpcQuestDialogOpenAck(endpoint.InteractionId, endpoint.NpcKey)),
                $"Altar Envoy with quest 653 opens the quest page (flags 3, no 0x200) at rate {(on ? 1 : 0)}");

            if (on)
            {
                await InvokeAsync(fixture.Handler,
                    CreateActionPacket(endpoint.InteractionId, TransporterProtocol.InitialRequestSubId));
                Check.True(fixture.ReadPackets().Skip(1).ToArray() is [var menu] &&
                    menu.SequenceEqual(PacketBuilder.NpcFunctionActionResponse(endpoint.InteractionId,
                        TransporterProtocol.DialogIndex,
                        [.. endpoint.Menu, .. TransporterProtocol.GetExtensionMenu(endpoint.NpcKey, endpoint.InteractionId)])),
                    "Altar Envoy transporter menu still answers a 10069 after the quest open");
            }
        }
    }

    private static RateRestore RateScope(bool on)
    {
        var previous = ServerRates.Current;
        var values = previous.Values.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        values[NpcIdleDescription.Key] = on ? 1m : 0m;
        ServerRates.Install(ServerRatesSnapshot.Create(values, previous.Revision + 1, DateTimeOffset.UtcNow,
            "npc-open-check", "test"));
        return new RateRestore(previous);
    }

    private sealed class RateRestore(ServerRatesSnapshot previous) : IDisposable
    {
        public void Dispose() => ServerRates.Install(previous);
    }
}
