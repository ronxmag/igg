using System.Buffers.Binary;
using Godswar.Server.Application.Finalise2;
using Godswar.Server.Application.Npc;
using Godswar.Server.Application.Rates;
using Godswar.Server.Packets;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// MAIL-P0: mail.postman_prize_chest is a catalog rate seeded 0. At 1 the Athens and Sparta Postmen answer the
/// Prize Chest open (10067 flags 0x40); at 0, with the Prize Chest itself off, and for the Megara Coast Postman they
/// do not. The Sparta Postman, dropped from the captured Sparta roster, is added back only while the switch is on.
/// </summary>
internal static partial class TransporterHandlerChecks
{
    public const string PostmanPrizeChestCheckName = "MAIL-P0 mail.postman_prize_chest: capital Postmen open the Prize Chest";

    public static async Task RunPostmanPrizeChestAsync()
    {
        Check.True(
            ServerRateCatalog.Definitions.SingleOrDefault(d => d.Key == PostmanPrizeChest.Key) is { DefaultValue: 0m },
            "mail.postman_prize_chest is a catalog rate seeded 0");
        Check.True(PostmanPrizeChest.IsCapitalPostman("Athens_018") && PostmanPrizeChest.IsCapitalPostman("Sparta_018") &&
                !PostmanPrizeChest.IsCapitalPostman("Megara_All_005") && !PostmanPrizeChest.IsCapitalPostman("Athens_123"),
            "only the two capital Postmen are doors to the Prize Chest");

        using (PostmanRateScope(1m, 1m))
        {
            var added = PostmanPrizeChest.SpartaPostmanSpawn(0, []);
            Check.True(added is [{ NpcKey: "Sparta_018", TemplateKey: "Sparta_018_Male21", MapId: 0 } spawn] &&
                    spawn.ObjectId == PostmanPrizeChest.SpartaPostmanObjectId && spawn.X == 9f && spawn.Z == -169f,
                "switch 1: the Sparta Postman is added to map 0 at 9,-169");
            Check.True(PostmanPrizeChest.SpartaPostmanSpawn(1, []).Count == 0, "switch 1: nothing added on Athens");
            Check.True(PostmanPrizeChest.SpartaPostmanSpawn(0, added).Count == 0, "an existing Sparta Postman is not doubled");
        }

        using (PostmanRateScope(0m, 1m))
        {
            Check.True(PostmanPrizeChest.SpartaPostmanSpawn(0, []).Count == 0, "switch 0: no Sparta Postman");
        }

        // The fixture needs a well-formed dialogue route; any menu does, the Postman branch answers before routes.
        var menu = TransporterProtocol.SpartaInitialMenuSubIds.ToArray();
        var athens = new Endpoint("Athens_018", "Athens", 5_157, 1, menu);
        var sparta = new Endpoint("Sparta_018", "Sparta", 33_943, 0, menu);
        var megara = new Endpoint("Megara_All_005", "Megara_All", 59_889, 18, menu);
        foreach (var (endpoint, rate, chest, expectChest, what) in new[]
                 {
                     (athens, 1m, 1m, true, "Athens Postman, switch 1"),
                     (sparta, 1m, 1m, true, "Sparta Postman, switch 1"),
                     (athens, 0m, 1m, false, "Athens Postman, switch 0"),
                     (sparta, 1m, 0m, false, "Sparta Postman, switch 1 but prize.prize_chest 0"),
                     (megara, 1m, 1m, false, "Megara Coast Postman, switch 1"),
                 })
        {
            using var scope = PostmanRateScope(rate, chest);
            await using var fixture = await CreateFixtureAsync(endpoint, level: 40);
            await InvokeAsync(fixture.Handler, CreateDialogOpenPacket(endpoint.InteractionId));
            var opens = fixture.ReadPackets()
                .Where(static p => p.Length >= 12 && BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(2)) == 10067)
                .ToArray();
            var isChest = opens.Length == 1 &&
                opens[0].SequenceEqual(PacketBuilder.NpcPrizeChestDialogOpenAck(endpoint.InteractionId, endpoint.NpcKey));
            Check.True(isChest == expectChest,
                $"{what}: {(expectChest ? "opens" : "does not open")} the Prize Chest (flags 0x40)");
        }
    }

    private static PostmanRateRestore PostmanRateScope(decimal postman, decimal prizeChest)
    {
        var previous = ServerRates.Current;
        var values = previous.Values.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        values[PostmanPrizeChest.Key] = postman;
        values[Finalise2RateKeys.PrizeChest] = prizeChest;
        ServerRates.Install(ServerRatesSnapshot.Create(values, previous.Revision + 1, DateTimeOffset.UtcNow,
            "mail-p0-check", "test"));
        return new PostmanRateRestore(previous);
    }

    private sealed class PostmanRateRestore(ServerRatesSnapshot previous) : IDisposable
    {
        public void Dispose() => ServerRates.Install(previous);
    }
}
