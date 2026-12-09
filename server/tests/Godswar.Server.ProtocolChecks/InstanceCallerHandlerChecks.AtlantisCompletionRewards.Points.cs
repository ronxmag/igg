using System.Buffers.Binary;
using Godswar.Server.Application.Rates;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;

namespace Godswar.Server.ProtocolChecks;

internal static partial class InstanceCallerHandlerChecks
{
    public const string AtlantisPointsCheckName = "ATLANTIS-POINTS (W64): Atlantis pays Points at x1 behind atlantis.pays_points";

    public static async Task RunAtlantisPointsAsync()
    {
        CheckRepetitionRewardSlots();
        await CheckAtlantisPaysAsync(paysPoints: true);
        await CheckAtlantisPaysAsync(paysPoints: false);
        Check.True(ServerRatesSnapshot.Default.Get(AtlantisCompletionRewardPolicy.PaysPointsKey) == 0m,
            "the switch defaults to 0 (absent row): Honor, as before");
    }

    /// <summary>Runs with two Atlantis rates changed on top of the current ones (the clear-gated scope's wave rate stays).</summary>
    internal static IDisposable WithAtlantisRates(decimal paysPoints, decimal honorMultiplier)
    {
        var previous = ServerRates.Current;
        var values = previous.Values.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        values[AtlantisCompletionRewardPolicy.PaysPointsKey] = paysPoints;
        values[ServerRateKeys.AtlantisHardPoints] = honorMultiplier;
        ServerRates.Install(ServerRatesSnapshot.Create(values, previous.Revision + 1, DateTimeOffset.UtcNow,
            "atlantis-points-check", "test"));
        return new RestoreRates(previous);
    }

    private sealed class RestoreRates(ServerRatesSnapshot previous) : IDisposable
    {
        public void Dispose() => ServerRates.Install(previous);
    }

    private static void CheckRepetitionRewardSlots()
    {
        var medusa = PacketBuilder.RepetitionReward(975);
        Check.True(medusa.Length == 104 && BinaryPrimitives.ReadInt32LittleEndian(medusa.AsSpan(92)) == 975 &&
            BinaryPrimitives.ReadInt32LittleEndian(medusa.AsSpan(96)) == 0 &&
            medusa.AsSpan().SequenceEqual(PacketBuilder.RepetitionReward(975,
                PacketBuilder.RepetitionRewardSimplePointOffset)),
            "Medusa's 10230 is unchanged: the amount at wire 92 (SimplePoint / Honor) only");
        var point = PacketBuilder.RepetitionReward(2800, PacketBuilder.RepetitionRewardHardPointOffset);
        Check.True(point.Length == 104 && BinaryPrimitives.ReadInt32LittleEndian(point.AsSpan(92)) == 0 &&
            BinaryPrimitives.ReadInt32LittleEndian(point.AsSpan(96)) == 2800 &&
            point.AsSpan(0, 92).SequenceEqual(medusa.AsSpan(0, 92)),
            "a Points 10230 carries the amount at wire 96 (HardPoint, \"Obtain N Point\") and 0 at wire 92");
        Check.Throws<ArgumentOutOfRangeException>(() => PacketBuilder.RepetitionReward(1, 100),
            "only the SimplePoint and HardPoint fields can be written");
    }

    private static async Task CheckAtlantisPaysAsync(bool paysPoints)
    {
        using (WithAtlantisRates(paysPoints ? 1m : 0m, 3m))
        {
            await using var fixture = await CreateAtlantisOpalFixtureAsync(null, null, partySize: 1);
            var registry = fixture.Leader.Registry;
            var store = new ScriptedAtlantisCompletionRewards(fixture.Characters);
            registry.ConfigureAtlantisCompletionRewards(store);
            var (runtime, initial) = await PrepareAtlantisDepartureAsync(fixture);
            var character = fixture.Leader.Character;
            character.MedusaHonorPoints = 1_000;
            character.ExchangePoint = 500;
            var packetsBefore = fixture.Leader.ReadPackets().Count;
            var completed = CompleteAtlantisRewardRun(runtime, initial);
            await registry.AdvanceMonsterWorldOnceAsync(completed.TerminalAt!.Value.AddSeconds(1), CancellationToken.None);
            var expected = paysPoints ? 2_800 : 8_400;
            var label = paysPoints ? "switch 1" : "switch 0";
            Check.True(store.Requests.Count == 1 && store.Requests[0].Award.HardPoints == expected &&
                store.Requests[0].Award.Currency ==
                    (paysPoints ? AtlantisRewardCurrency.Point : AtlantisRewardCurrency.Honor),
                $"{label}: a full clear at x3 pays {expected} " + (paysPoints ? "Points (x1)" : "Honor (x3)"));
            Check.True(paysPoints
                    ? character.ExchangePoint == 500 + 2_800 && character.MedusaHonorPoints == 1_000
                    : character.MedusaHonorPoints == 1_000 + 8_400 && character.ExchangePoint == 500,
                $"{label}: the paid balance rises and the other one stays");
            var packets = fixture.Leader.ReadPackets().Skip(packetsBefore).ToArray();
            var rewardIndex = Array.FindIndex(packets, packet => ReadOpcode(packet) == Opcodes.RepetitionReward);
            Check.True(rewardIndex >= 0 && rewardIndex + 1 < packets.Length, $"{label}: a 10230 reward line is sent");
            var reward = packets[rewardIndex];
            var detail = packets[rewardIndex + 1];
            Check.True(
                BinaryPrimitives.ReadInt32LittleEndian(reward.AsSpan(92)) == (paysPoints ? 0 : 8_400) &&
                BinaryPrimitives.ReadInt32LittleEndian(reward.AsSpan(96)) == (paysPoints ? 2_800 : 0),
                $"{label}: the 10230 carries the award at wire " + (paysPoints ? "96 (Point)" : "92 (Honor)"));
            Check.True(ReadOpcode(detail) == 10043 &&
                BinaryPrimitives.ReadInt32LittleEndian(detail.AsSpan(124)) == character.MedusaHonorPoints &&
                BinaryPrimitives.ReadInt32LittleEndian(detail.AsSpan(128)) == character.ExchangePoint,
                $"{label}: a PlayerDetail right after the 10230 sets Honor (124) and Point (128) absolutely");
        }
    }
}
