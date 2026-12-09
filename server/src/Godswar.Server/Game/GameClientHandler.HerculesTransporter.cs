using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

// HERCULES-WAVES (the admin 2026-11-26): "trial of hercules has a transporter at the bottom, should we have this lead to
// anywhere like back to main city once done?" The map's portal model (scene_transport_01) is scenery the client
// cannot click, so a Main City Transporter stands beside it (HerculesTrialPolicy). Its one function is the client's
// own "back to the main city" window (97). Once the run is over it is the shared end-window leave: that member goes
// to his faction capital at once, through the same authoritative instance exit as the end panel's leave control (so
// the run's roster, membership and instance retirement stay right). Before that it refuses with a note.
internal sealed partial class GameClientHandler
{
    private async Task<bool> TryHandleHerculesTransporterOpenAsync(
        NpcSpawnDefinition npc,
        CancellationToken cancellationToken)
    {
        if (!HerculesTrialPolicy.IsTransporter(npc))
        {
            return false;
        }
        if (!HerculesTrialPolicy.IsTransporterEnabled) // switched off after this map was loaded: plain description
        {
            await SendNpcDescriptionOpenAsync(npc, cancellationToken);
            return true;
        }

        await _session.SendAsync(
            PacketBuilder.NpcDialogOpenAck(
                npc.InteractionId,
                [HerculesTrialPolicy.TransporterFunction],
                npc.NpcKey),
            cancellationToken,
            "HerculesTransporterOpen");
        Console.WriteLine($"[hercules] transporter open character={_character?.Name ?? "<none>"} npc={npc.InteractionId}");
        return true;
    }

    private async Task<bool> TryHandleHerculesTransporterActionAsync(
        NpcSpawnDefinition npc,
        int dialogIndex,
        int subId,
        CancellationToken cancellationToken)
    {
        if (!HerculesTrialPolicy.IsTransporter(npc))
        {
            return false;
        }
        if (!HerculesTrialPolicy.IsTransporterEnabled || // review fix: the switch applies at once
            _character is not { CurrentHp: > 0 } character ||
            character.CurrentMap != HerculesTrialPolicy.MapId ||
            dialogIndex != HerculesTrialPolicy.TransporterFunction ||
            subId != -1 ||
            !IsWithinHerculesTransporterDistance(npc))
        {
            Console.WriteLine(
                $"[hercules] transporter click ignored character={_character?.Name ?? "<none>"} " +
                $"dialog={dialogIndex} subId={subId}");
            return true;
        }

        if (_registry.TryResolveInstanceRunEndLeave(_session, null, 0, DateTimeOffset.UtcNow, out var leave))
        {
            var transferred = await TryBeginAuthoritativeInstanceTransitionAsync(leave, cancellationToken);
            Console.WriteLine(
                $"[hercules] transporter home character={character.Name} " +
                $"instance={leave.ExpectedSourceWorldInstanceId} target={leave.TargetMapId} transferred={transferred}");
            return true;
        }

        // W52 (lead 27 Nov): after the clear the reward is already written, so the transporter takes a member home at once
        // even while the bonus waves run (he misses them).
        if (_registry.TryResolveHerculesHeldLeave(_session, out var heldLeave))
        {
            await _session.SendAsync(PacketBuilder.PersonalNotice(System.Text.Encoding.ASCII.GetBytes(
                HerculesTrialPolicy.TransporterMissWavesNote)), cancellationToken, "HerculesTransporterMissWaves");
            var left = await TryBeginAuthoritativeInstanceTransitionAsync(heldLeave, cancellationToken);
            Console.WriteLine(
                $"[hercules] transporter home during the waves character={character.Name} " +
                $"instance={heldLeave.ExpectedSourceWorldInstanceId} target={heldLeave.TargetMapId} transferred={left}");
            return true;
        }

        var inRun = _registry.TryGetTrainingGroundInstance(_session, out _);
        await _session.SendAsync(
            PacketBuilder.ServerNote(inRun
                ? HerculesTrialPolicy.TransporterNotDoneNote
                : HerculesTrialPolicy.TransporterNoRunNote),
            cancellationToken,
            "HerculesTransporterRefused");
        Console.WriteLine(
            $"[hercules] transporter refused character={character.Name} " +
            $"reason={(inRun ? "run-not-over" : "no-run")}");
        return true;
    }

    private bool IsWithinHerculesTransporterDistance(NpcSpawnDefinition npc)
    {
        if (_character is null)
        {
            return false;
        }
        var deltaX = (double)_character.PositionX - npc.X;
        var deltaZ = (double)_character.PositionZ - npc.Z;
        const double maximum = HerculesTrialPolicy.TransporterInteractionRadius;
        return double.IsFinite(deltaX) && double.IsFinite(deltaZ) &&
            deltaX * deltaX + deltaZ * deltaZ <= maximum * maximum;
    }
}
