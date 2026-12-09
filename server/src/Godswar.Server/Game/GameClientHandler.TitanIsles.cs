using Godswar.Server.Application.Npc;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;

namespace Godswar.Server.Game;

/// <summary>
/// ENDGAME (the admin 26 Nov): the Isles of the Titans' player-facing half: the Instance Caller's root 18 (page and the
/// three difficulty buttons, through the shared Training Ground entry) and the in-map portal route with the boss seal.
/// </summary>
internal sealed partial class GameClientHandler
{
    /// <summary>ENDGAME: whether this session's login manifest carried the Isles' map-41 MD5 (the switch was on at login).</summary>
    private bool _titanIslesManifest;

    private async Task HandleTitanIslesCallerAsync(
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
            Console.Error.WriteLine($"[titans] rejected non-canonical caller request npc={npcId}");
            return;
        }

        if (!TitanIslesPolicy.IsOpen)
        {
            ClearInstanceCallerPageContext();
            await _session.SendAsync(PacketBuilder.ServerNote(TitanIslesPolicy.ClosedNote), cancellationToken,
                "TitanIslesClosed");
            return;
        }

        if (!_titanIslesManifest)
        {
            ClearInstanceCallerPageContext();
            await _session.SendAsync(PacketBuilder.ServerNote(TitanIslesPolicy.RelogNote), cancellationToken,
                "TitanIslesRelog");
            return;
        }

        if (InstanceCallerProtocol.TryGetTitanIslesPage(dialogIndex, subId, arguments, out var pageSubIds))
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
                InstanceCallerProtocol.TitanIslesRootSubId,
                sourceWorldInstanceId,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow + InstanceCallerProtocol.PageContextLifetime);
            await _session.SendAsync(PacketBuilder.NpcFunctionActionResponse(npcId, dialogIndex, pageSubIds),
                cancellationToken, "TitanIslesPage");
            return;
        }

        if (!InstanceCallerProtocol.TryResolveTitanIslesEntry(dialogIndex, subId, arguments, out var difficulty))
        {
            return;
        }

        var context = _instanceCallerPageContext;
        ClearInstanceCallerPageContext();
        if (!IsCurrentInstanceCallerPageContext(context, route, npcId, dialogIndex,
                InstanceCallerProtocol.TitanIslesRootSubId))
        {
            Console.Error.WriteLine($"[titans] rejected entry without current page context npc={npcId}");
            return;
        }

        await BeginTrainingGroundEntryAsync(
            difficulty.Destination,
            difficulty.GateKey,
            difficulty.DisplayName,
            npcId,
            dialogIndex,
            cancellationToken);
    }

    /// <summary>
    /// Map 41's portal pads: every pad of an isle leads to the next isle (TitanIslesPolicy.NextIsle); the pads into the
    /// boss isle stay sealed until the run's three mini-bosses are dead (the player stays where they are, with a note).
    /// </summary>
    private async Task<bool> TryApplyTitanIslesPortalAsync(AcceptedMapMovementSegment movement,
        CancellationToken cancellationToken)
    {
        var length = Math.Sqrt(Math.Pow(movement.End.X - movement.Start.X, 2) + Math.Pow(movement.End.Z - movement.Start.Z, 2));
        if (_character is null || movement.MapId != _character.CurrentMap || movement.MapId != TitanIslesPolicy.MapId ||
            !MapTraversalLimits.IsFiniteAndBounded(movement.Start) || !MapTraversalLimits.IsFiniteAndBounded(movement.End) ||
            length < MapTraversalLimits.MinimumAcceptedSegmentLength || length > MapTraversalLimits.MaximumAcceptedSegmentLength ||
            !TitanIslesPolicy.TryResolvePortal(movement.MapId, movement.Start.X, movement.Start.Z, movement.End.X,
                movement.End.Z, MapPortalTriggerRadius, out var from, out var to, out var x, out var z))
        {
            return false;
        }

        if (to == TitanIslesPolicy.BossIsle && !_registry.IsTitanIslesSealBroken(_session))
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= _titanSealNoteAt)
            {
                _titanSealNoteAt = now.AddSeconds(5);
                // A centred line, not a note box: the player is walking (no pop-ups in the way of play).
                await _session.SendAsync(PacketBuilder.CenteredRedAnnouncement(TitanIslesPolicy.SealNote), cancellationToken,
                    "TitanIslesSeal");
                Console.WriteLine($"[titans] seal holds character={_character.Name} isle={from}");
            }
            return false;
        }

        var mapId = _character.CurrentMap;
        var outcome = await TryBeginSameMapSceneTransitionAsync(x, z, $"titans-portal:{from}->{to}",
            () => _character?.CurrentMap == mapId, cancellationToken);
        if (outcome == SceneTransitionOutcome.RejectedWithoutRelocation)
        {
            return false;
        }

        _registry.RecordTitanIslesReach(_session, to); // TITAN-FERRY: the party's furthest isle
        Console.WriteLine($"[titans] portal character={_character.Name} isle={from}->{to} landing={x},{z} outcome={outcome}");
        return true;
    }

    private DateTimeOffset _titanSealNoteAt;
}
