using Godswar.Server.Domain.World.Content;
using Godswar.Server.Game;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// DUEL-ARENA (26 Nov 2026): Team PK mode 3 is projected for players on map 57 while the arena switch is on
/// (spawn 10021 byte 0x50, status 10166 byte 232, local and remote); every frame off the arena map, and every
/// frame with the switch off, is byte-identical to the build before. Plus the Physician's treatment table.
/// </summary>
internal static class DuelArenaPkModeChecks
{
    public const string CheckName =
        "Duel Arena: Team PK mode on map 57 only, frames elsewhere unchanged; physician prices";

    private const int SpawnPkOffset = 0x50;
    private const int StatusPkOffset = 232;
    private const uint RemoteObjectId = 7_777;

    public static Task RunAsync()
    {
        try
        {
            CheckProjection();
            CheckPhysician();
        }
        finally
        {
            ArenaFeatureGates.Override = null;
        }
        return Task.CompletedTask;
    }

    private static void CheckProjection()
    {
        foreach (var (map, x, z) in new (byte, float, float)[]
                 { (57, -5f, 32f), (57, -104f, 96f), (13, 100f, -100f), (1, 165f, -97f), (68, 0f, 0f) })
        {
            foreach (var camp in new byte[] { 0, 1 })
            {
                var player = Player(map, x, z, camp);
                ArenaFeatureGates.Override = false;
                var spawnOff = PacketBuilder.PlayerWorldSpawn(player, RemoteObjectId);
                var localOff = PacketBuilder.PlayerStatusUpdate(player, ClientStatusAggregate.Empty);
                var remoteOff = PacketBuilder.RemotePlayerStatusUpdate(
                    player, RemoteObjectId, ClientStatusAggregate.Empty, pkMode: null);
                var dummyOff = PacketBuilder.RemotePlayerStatusUpdate(
                    player, RemoteObjectId, ClientStatusAggregate.Empty, pkMode: 1);
                ArenaFeatureGates.Override = true;
                var spawnOn = PacketBuilder.PlayerWorldSpawn(player, RemoteObjectId);
                var localOn = PacketBuilder.PlayerStatusUpdate(player, ClientStatusAggregate.Empty);
                var remoteOn = PacketBuilder.RemotePlayerStatusUpdate(
                    player, RemoteObjectId, ClientStatusAggregate.Empty, pkMode: null);
                var dummyOn = PacketBuilder.RemotePlayerStatusUpdate(
                    player, RemoteObjectId, ClientStatusAggregate.Empty, pkMode: 1);
                var label = $"map {map} ({x},{z}) camp {camp}";

                Check.Equal((byte)5, spawnOff[SpawnPkOffset], $"{label}: switch off keeps the captured spawn mode 5");
                Check.Equal((byte)5, localOff[StatusPkOffset], $"{label}: switch off keeps the captured local mode 5");
                Check.Equal((byte)5, remoteOff[StatusPkOffset], $"{label}: switch off keeps the captured remote mode 5");
                Check.Equal((byte)1, dummyOn[StatusPkOffset], $"{label}: an explicit training-dummy mode 1 still wins");
                Check.True(dummyOff.AsSpan().SequenceEqual(dummyOn) || map == 57,
                    $"{label}: training-dummy frames off the arena are unchanged");
                if (map == DuelArenaCombatArea.MapId)
                {
                    Check.Equal(DuelArenaPkMode.TeamMode, spawnOn[SpawnPkOffset], $"{label}: arena spawn is Team mode");
                    Check.Equal(DuelArenaPkMode.TeamMode, localOn[StatusPkOffset], $"{label}: arena local status is Team mode");
                    Check.Equal(DuelArenaPkMode.TeamMode, remoteOn[StatusPkOffset], $"{label}: arena remote status is Team mode");
                    Check.True(OnlyByteDiffers(spawnOff, spawnOn, SpawnPkOffset), $"{label}: spawn differs only in the PK byte");
                    Check.True(OnlyByteDiffers(localOff, localOn, StatusPkOffset), $"{label}: local status differs only in the PK byte");
                    Check.True(OnlyByteDiffers(remoteOff, remoteOn, StatusPkOffset), $"{label}: remote status differs only in the PK byte");
                }
                else
                {
                    Check.True(spawnOff.AsSpan().SequenceEqual(spawnOn), $"{label}: spawn frame unchanged off the arena");
                    Check.True(localOff.AsSpan().SequenceEqual(localOn), $"{label}: local status unchanged off the arena");
                    Check.True(remoteOff.AsSpan().SequenceEqual(remoteOn), $"{label}: remote status unchanged off the arena");
                }
            }
        }

        ArenaFeatureGates.Override = true;
        Check.True(DuelArenaPkMode.For(null) is null, "no character, no projection");
        ArenaFeatureGates.Override = false;
        Check.True(DuelArenaPkMode.For(Player(57, -5f, 32f, 0)) is null, "switch off, no projection");
    }

    private static void CheckPhysician()
    {
        foreach (var (sub, hp, mp, silver, result) in new (int, bool, bool, int, int)[]
                 { (100, true, false, 2_500, 110), (101, false, true, 1_500, 111), (102, true, true, 3_000, 112) })
        {
            Check.True(DuelArenaServiceProtocol.TryGetTreatment(sub, out var treatment), $"physician button {sub} exists");
            Check.True(treatment.Hp == hp && treatment.Mp == mp, $"physician button {sub} restores the right pools");
            Check.Equal(silver, treatment.Silver, $"physician button {sub} costs the client's printed price");
            Check.Equal(result, treatment.ResultSubId, $"physician button {sub} answers with its NpcFunHpmp result line");
        }
        foreach (var sub in new[] { -1, 1, 103, 110, 118, 120 })
        {
            Check.True(!DuelArenaServiceProtocol.TryGetTreatment(sub, out _), $"sub {sub} is not a treatment");
        }
        Check.Equal(118, DuelArenaServiceProtocol.InsufficientFundsResultSubId, "insufficient funds is NF_L0_HM102 (118)");
    }

    private static bool OnlyByteDiffers(byte[] before, byte[] after, int offset)
    {
        if (before.Length != after.Length)
        {
            return false;
        }
        for (var index = 0; index < before.Length; index++)
        {
            if (index != offset && before[index] != after[index])
            {
                return false;
            }
        }
        return true;
    }

    private static GameCharacter Player(byte map, float x, float z, byte camp) =>
        new()
        {
            Id = 4_242,
            AccountId = 4_242,
            Name = "Duelist",
            CurrentMap = map,
            PositionX = x,
            PositionZ = z,
            Camp = camp,
            Level = 120,
            CurrentHp = 10_000,
            MaxHp = 10_000,
            CurrentMp = 500,
            MaxMp = 500
        };
}
