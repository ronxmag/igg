using Godswar.Server.Application.Npc;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;

namespace Godswar.Server.Game;

/// <summary>
/// HEMLOCK (the admin 28 Nov): Hemlock Island's player-facing half: the Instance Caller's root 19 (page and the Enter
/// button, through the shared Training Ground entry) and the in-map pad route with the Hydra's seal. The pattern of
/// GameClientHandler.TitanIsles.cs.
/// </summary>
internal sealed partial class GameClientHandler
{
    /// <summary>HEMLOCK: whether this session's login manifest carried the Cyclades MD5 for map 43 (the switch was on at login).</summary>
    private bool _hemlockIsleManifest;

    private DateTimeOffset _hemlockSealNoteAt;

    private async Task HandleHemlockIsleCallerAsync(
        GamePacket packet,
        NpcDialogueRouteDefinition route,
        uint npcId,
        int dialogIndex,
        int subId,
        IReadOnlyList<int> arguments,
        CancellationToken cancellationToken)
    {
        if (_account is null || _character is null)
        {
            return;
        }

        if (!IsCanonicalInstanceCallerAction(packet, route, npcId, dialogIndex))
        {
            Console.Error.WriteLine($"[hemlock] rejected non-canonical caller request npc={npcId}");
            return;
        }

        if (!HemlockIslePolicy.IsOpen)
        {
            ClearInstanceCallerPageContext();
            await _session.SendAsync(PacketBuilder.ServerNote(HemlockIslePolicy.ClosedNote), cancellationToken,
                "HemlockIsleClosed");
            return;
        }

        if (!_hemlockIsleManifest)
        {
            ClearInstanceCallerPageContext();
            await _session.SendAsync(PacketBuilder.ServerNote(HemlockIslePolicy.RelogNote), cancellationToken,
                "HemlockIsleRelog");
            return;
        }

        if (InstanceCallerProtocol.TryGetHemlockIslePage(dialogIndex, subId, arguments, out var pageSubIds))
        {
            if (!_registry.TryGetSessionWorldInstanceId(_session, out var sourceWorldInstanceId))
            {
                ClearInstanceCallerPageContext();
                return;
            }

            _instanceCallerPageContext = new InstanceCallerPageContext(
                _account.Id,
                _character.Id,
                route.NpcKey,
                npcId,
                dialogIndex,
                InstanceCallerProtocol.HemlockIsleRootSubId,
                sourceWorldInstanceId,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow + InstanceCallerProtocol.PageContextLifetime);
            await _session.SendAsync(PacketBuilder.NpcFunctionActionResponse(npcId, dialogIndex, pageSubIds),
                cancellationToken, "HemlockIslePage");
            return;
        }

        if (!InstanceCallerProtocol.TryResolveHemlockIsleEntry(dialogIndex, subId, arguments))
        {
            return;
        }

        var context = _instanceCallerPageContext;
        ClearInstanceCallerPageContext();
        if (!IsCurrentInstanceCallerPageContext(context, route, npcId, dialogIndex,
                InstanceCallerProtocol.HemlockIsleRootSubId))
        {
            Console.Error.WriteLine($"[hemlock] rejected entry without current page context npc={npcId}");
            return;
        }

        await BeginTrainingGroundEntryAsync(
            HemlockIslePolicy.Destination,
            HemlockIslePolicy.GateKey,
            HemlockIslePolicy.DisplayName,
            npcId,
            dialogIndex,
            cancellationToken);
    }

    /// <summary>
    /// Map 43's pads: every pad of a route isle leads to the next one (HemlockIslePolicy.NextIsle); the pads into the
    /// Hydra's isle stay sealed until the run's two mini-bosses are dead (the player stays, with a centred line).
    /// </summary>
    private async Task<bool> TryApplyHemlockIslePortalAsync(AcceptedMapMovementSegment movement,
        CancellationToken cancellationToken)
    {
        var length = Math.Sqrt(Math.Pow(movement.End.X - movement.Start.X, 2) + Math.Pow(movement.End.Z - movement.Start.Z, 2));
        if (_character is null || movement.MapId != _character.CurrentMap || movement.MapId != HemlockIslePolicy.MapId ||
            !MapTraversalLimits.IsFiniteAndBounded(movement.Start) || !MapTraversalLimits.IsFiniteAndBounded(movement.End) ||
            length < MapTraversalLimits.MinimumAcceptedSegmentLength || length > MapTraversalLimits.MaximumAcceptedSegmentLength ||
            !HemlockIslePolicy.TryResolvePortal(movement.MapId, movement.Start.X, movement.Start.Z, movement.End.X,
                movement.End.Z, MapPortalTriggerRadius, out var from, out var to, out var x, out var z))
        {
            return false;
        }

        if (to == HemlockIslePolicy.BossIsle && !_registry.IsHemlockIsleSealBroken(_session))
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= _hemlockSealNoteAt)
            {
                _hemlockSealNoteAt = now.AddSeconds(5);
                // A centred line, not a note box: the player is walking (no pop-ups in the way of play).
                await _session.SendAsync(PacketBuilder.CenteredRedAnnouncement(HemlockIslePolicy.SealNote), cancellationToken,
                    "HemlockIsleSeal");
                Console.WriteLine($"[hemlock] seal holds character={_character.Name} isle={from}");
            }
            return false;
        }

        var mapId = _character.CurrentMap;
        var outcome = await TryBeginSameMapSceneTransitionAsync(x, z, $"hemlock-portal:{from}->{to}",
            () => _character?.CurrentMap == mapId, cancellationToken);
        if (outcome == SceneTransitionOutcome.RejectedWithoutRelocation)
        {
            return false;
        }

        Console.WriteLine($"[hemlock] portal character={_character.Name} isle={from}->{to} landing={x},{z} outcome={outcome}");
        return true;
    }
}
