using Godswar.Server.Domain.World.Content;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;

namespace Godswar.Server.ProtocolChecks;

internal static partial class InstanceCallerHandlerChecks
{
    public const string AtlantisReviveCheckName =
        "Atlantis native revival returns dead members to the instance entrance";

    public static async Task RunAtlantisReviveAsync()
    {
        var daily = new ScriptedLegacyInstanceDailyEntryStore();
        await using var fixture = await CreateAtlantisOpalFixtureAsync(
            daily,
            null,
            partySize: 2);
        var leader = fixture.Leader;
        await EnterAtlantisAsync(fixture, InstanceCallerProtocol.AtlantisEnterSubId);
        var instanceId = GetSourceInstanceId(leader);
        await CompleteAtlantisSceneReadinessAsync(leader.Handler);
        foreach (var follower in fixture.Followers)
        {
            await CompleteAtlantisSceneReadinessAsync(follower.Handler);
        }

        leader.Character.CurrentHp = 0;
        leader.Character.CurrentMp = 0;
        leader.Character.PositionX = -250f;
        leader.Character.PositionZ = 180f;
        leader.Registry.UpdateCharacter(
            leader.Session,
            leader.Character,
            advanceWorldRevision: false);
        var previousLife = leader.Registry.GetPlayerLifeRevision(
            leader.Session);
        var packetCount = leader.ReadPackets().Count;

        await InvokeAsync(
            leader.Handler,
            CreateWonderlandRevivePacket(0x1448));

        var destination = InstanceCallerProtocol.TryResolveInvitedInstance(
            InstanceCallerProtocol.AtlantisClientSceneId,
            out var resolved)
            ? resolved
            : throw new InvalidOperationException(
                "Atlantis entrance is missing from the instance catalog.");
        var emitted = leader.ReadPackets().Skip(packetCount).ToArray();
        Check.True(
            !leader.Session.IsDisconnected &&
            leader.Character.CurrentMap ==
                DynamicDungeonContentMapPolicy.AtlantisPortalMapId &&
            leader.Registry.TryGetSessionWorldInstanceId(
                leader.Session,
                out var revivedInstanceId) &&
            revivedInstanceId == instanceId &&
            leader.Character.PositionX == destination.TargetX &&
            leader.Character.PositionZ == destination.TargetZ &&
            leader.Character.CurrentHp ==
                Math.Max(1, leader.Character.MaxHp / 10) &&
            leader.Character.CurrentMp ==
                Math.Max(0, leader.Character.MaxMp / 10) &&
            leader.Registry.GetPlayerLifeRevision(leader.Session) ==
                previousLife + 1 &&
            emitted.Count(packet => ReadOpcode(packet) == Opcodes.SceneChange) == 1 &&
            emitted.Any(packet => packet.SequenceEqual(
                PacketBuilder.SceneChange(
                    0x1448,
                    destination.TargetX,
                    y: 0f,
                    destination.TargetZ,
                    DynamicDungeonContentMapPolicy.AtlantisPortalMapId))),
            "native free revival restores ten percent and scene-changes a dead " +
            "Atlantis member to the exact run entrance, not the saved capital position");
    }
}
