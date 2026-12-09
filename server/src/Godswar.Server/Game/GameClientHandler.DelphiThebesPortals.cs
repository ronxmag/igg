using Godswar.Server.Application.Gates;
using Godswar.Server.Application.North;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

// DELPHI-THEBES (the admin 26 Nov): walking into the Delphi Forest ring goes to Thebes; the Thebes ring goes to Delphi Forest
// at Lv140+ (gate portal.thebes_delphi). Off unless travel.delphi_thebes_portals = 1.
internal sealed partial class GameClientHandler
{
    private DateTimeOffset _delphiThebesRefusalNoteAt = DateTimeOffset.MinValue;

    private async Task<bool> TryApplyDelphiThebesPortalAsync(AcceptedMapMovementSegment movement,
        CancellationToken cancellationToken)
    {
        var length = Math.Sqrt(Math.Pow(movement.End.X - movement.Start.X, 2) + Math.Pow(movement.End.Z - movement.Start.Z, 2));
        if (_character is null || !DelphiThebesPortals.IsEnabled || movement.MapId != _character.CurrentMap ||
            _character.CurrentHp <= 0 ||
            !MapTraversalLimits.IsFiniteAndBounded(movement.Start) || !MapTraversalLimits.IsFiniteAndBounded(movement.End) ||
            length < MapTraversalLimits.MinimumAcceptedSegmentLength || length > MapTraversalLimits.MaximumAcceptedSegmentLength ||
            !DelphiThebesPortals.TryResolve(movement.MapId, movement.Start.X, movement.Start.Z, movement.End.X,
                movement.End.Z, MapPortalTriggerRadius, out var portal))
        {
            return false;
        }

        if (portal.MinimumLevel > 1)
        {
            var band = GateRules.Band(DelphiThebesPortals.GateKey, portal.MinimumLevel, GateCatalog.LevelCap);
            var gmSkips = GateRules.GmMaySkip(DelphiThebesPortals.GateKey) &&
                await HasOperatorPowerAsync(Godswar.Server.Application.Operators.GmPowerPolicy.GateBypass, cancellationToken);
            if (!gmSkips && (_character.Level < band.Minimum || _character.Level > band.Maximum))
            {
                await SendDelphiThebesRefusalAsync(DelphiThebesPortals.LevelNote(band.Minimum), "DelphiThebesPortalLevel",
                    $"level gate rejected character={_character.Name} level={_character.Level} " +
                    $"required={band.Minimum}-{band.Maximum} source={band.MinimumSource}", cancellationToken);
                return false; // the move itself stands; the player just stays in Thebes
            }

            // The Gates page can close this gate or give it opening times (schedule_mode), like any other gate.
            if (!gmSkips && !GateSchedules.IsOpen(DelphiThebesPortals.GateKey, _realmCalendar, DateTimeOffset.UtcNow))
            {
                await SendDelphiThebesRefusalAsync(DelphiThebesPortals.ClosedNote, "DelphiThebesPortalClosed",
                    $"schedule gate rejected character={_character.Name} mode=" +
                    GateRules.Mode(DelphiThebesPortals.GateKey).ToString().ToLowerInvariant(), cancellationToken);
                return false;
            }
        }

        var outcome = await TryBeginMapTransitionAsync(checked((byte)portal.TargetMapId), portal.ArrivalX, portal.ArrivalZ,
            $"delphi-thebes:{portal.MapId}->{portal.TargetMapId}", cancellationToken);
        Console.WriteLine($"[delphi-thebes] portal character={_character.Name} level={_character.Level} " +
            $"map={portal.MapId}->{portal.TargetMapId} arrival={portal.ArrivalX},{portal.ArrivalZ} outcome={outcome}");
        return outcome != SceneTransitionOutcome.RejectedWithoutRelocation;
    }

    // One note per RefusalNoteInterval while the player keeps walking in the ring (the client draws it as an OK box).
    private async Task SendDelphiThebesRefusalAsync(string note, string label, string log, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _delphiThebesRefusalNoteAt < DelphiThebesPortals.RefusalNoteInterval)
        {
            return;
        }

        _delphiThebesRefusalNoteAt = now;
        await _session.SendAsync(PacketBuilder.ServerNote(note), cancellationToken, label);
        Console.WriteLine($"[delphi-thebes] {log}");
    }
}
