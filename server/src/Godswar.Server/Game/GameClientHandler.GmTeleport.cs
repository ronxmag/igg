using Godswar.Server.Application.North;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Domain.World.Instances;
using WorldMapId = Godswar.Server.Domain.World.Instances.MapId;

namespace Godswar.Server.Game;

// GM-TELEPORT (the admin 26 Nov): /maps lists every map a GM may jump to, /tp <id|name> goes there. Both are operator
// commands, so the GM flag check, the GM power policy (cmd.maps, cmd.tp) and operator_log apply exactly as for /move,
// and the GM window's Maps tile only sends "/tp <id>": the server picks the landing, never the client.
//  * An open map: the GM lands at that map's own landing point (GmTeleportCatalog; north maps prefer the live camp
//    arrival the transporters use).
//  * An instance map: the GM gets a private run of their own. No daily entry is claimed, no party is needed, nobody
//    else is admitted. Training-ground maps (Heracles 210, the Warriors' grounds 201-203/206, the Isles of the Titans
//    41) start their real encounter (timer, score, waves, the Titans' lords) with the GM as the only member; the other
//    instance maps (Medusa, Atlantis, Wonderland, Bay under Attack) open a plain run: the map and its own spawns, no
//    encounter script, because their starters need a real party roster, Opal payments or a capacity ledger.
//  * The Isles of the Titans follow instance.titans_entry like every player: closed = refused, and a GM who logged in
//    before they opened must log in again (the client needs the map-41 swap it gets at login).
internal sealed partial class GameClientHandler
{
    private async Task<string> OperatorMapsAsync(string[] args, CancellationToken cancellationToken)
    {
        await _registry.RetireEmptyGmRunsAsync(cancellationToken);
        if (args.Length == 1)
        {
            return "/tp <number or name> goes there. Instances open a private run (/leave to come back).\n" +
                string.Join('\n', GmTeleportCatalog.DescribeLines());
        }

        var word = string.Join(' ', args[1..]);
        if (Enum.TryParse<GmTeleportCategory>(word, ignoreCase: true, out var category) &&
            Enum.IsDefined(category))
        {
            return string.Join('\n', GmTeleportCatalog.DescribeLines(category));
        }

        var found = GmTeleportCatalog.All
            .Where(map => map.Name.Contains(word, StringComparison.OrdinalIgnoreCase))
            .Select(map => $"{map.MapId} {map.Name} ({map.Category})")
            .ToArray();
        return found.Length == 0 ? $"no map matches \"{word}\"" : string.Join('\n', found);
    }

    private async Task<string> OperatorTeleportToMapAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 2)
        {
            return "usage: /tp <map number or name> [trial|ordeal|apotheosis]   (/maps lists them)";
        }

        await _registry.RetireEmptyGmRunsAsync(cancellationToken);
        var difficultyWord = args.Length >= 3 && args[^1].ToLowerInvariant() is "trial" or "ordeal" or "apotheosis"
            ? args[^1].ToLowerInvariant()
            : null;
        var query = string.Join(' ', difficultyWord is null ? args[1..] : args[1..^1]);
        var lookup = GmTeleportCatalog.Resolve(query);
        if (lookup.Map is not { } map)
        {
            return lookup.Ambiguous.Count > 0
                ? "which one? " + string.Join(", ", lookup.Ambiguous.Select(static m => $"{m.MapId} {m.Name}"))
                : $"no map \"{query}\" in the list (/maps)";
        }

        if (_character is null)
        {
            return "not in the world";
        }

        if (!_registry.TryGetSessionWorldInstanceId(_session, out var source) ||
            !_registry.TryGetWorldInstance(source, out var here))
        {
            return "not in the world";
        }

        if (here.Kind != InstanceKind.OpenWorld)
        {
            return "you are in a run: /leave first (the Leave button), then pick the map";
        }

        string result;
        if (map.IsInstance)
        {
            result = await OperatorOpenGmRunAsync(map, source, here.RealmId, difficultyWord, cancellationToken);
        }
        else
        {
            var (x, z) = map.Landing(_character.Camp);
            if (NorthCampArrival.TryGet(map.MapId, out var campX, out var campZ))
            {
                (x, z) = (campX, campZ);
            }

            var moved = await OperatorTeleportSelfAsync(checked((byte)map.MapId), x, z, cancellationToken);
            result = $"{map.Name}: {moved}";
        }

        await LogOperatorAsync("tp", _character.Name, $"map={map.MapId} {map.Name} result={result}", cancellationToken);
        return result;
    }

    private async Task<string> OperatorOpenGmRunAsync(
        GmTeleportMap map,
        WorldInstanceId source,
        RealmId realm,
        string? difficultyWord,
        CancellationToken cancellationToken)
    {
        var mapId = checked((byte)map.MapId);
        var kind = default(InstanceCallerEntryKind);
        TrainingGroundDefinition? ground = null;
        if (mapId == TitanIslesPolicy.MapId)
        {
            if (!TitanIslesPolicy.IsOpen)
            {
                return $"{map.Name}: closed ({TitanIslesPolicy.EntryKey} = 0), so no run was opened";
            }

            if (!_titanIslesManifest)
            {
                return $"{map.Name}: opened after you logged in. Log in again, then try";
            }

            kind = difficultyWord switch
            {
                "ordeal" => InstanceCallerEntryKind.TitanIslesOrdeal,
                "apotheosis" => InstanceCallerEntryKind.TitanIslesApotheosis,
                _ => InstanceCallerEntryKind.TitanIslesTrial
            };
            if (!TrainingGroundPolicy.TryGetGround(mapId, kind, out var titans))
            {
                return $"{map.Name}: no ground for {kind}";
            }

            ground = titans;
        }
        else if (TrainingGroundPolicy.TryGetGround(mapId, out var training))
        {
            ground = training;
            kind = training.EntryKind;
        }

        if (!_registry.TryReserveGmRunSlot())
        {
            return $"{map.Name}: {GmTeleportCatalog.MaximumGmRuns} GM runs are already open; /leave yours or wait a minute";
        }

        try
        {
            return await OpenReservedGmRunAsync(map, mapId, source, realm, kind, ground, cancellationToken);
        }
        finally
        {
            _registry.ReleaseGmRunSlot();
        }
    }

    private async Task<string> OpenReservedGmRunAsync(
        GmTeleportMap map,
        byte mapId,
        WorldInstanceId source,
        RealmId realm,
        InstanceCallerEntryKind kind,
        TrainingGroundDefinition? ground,
        CancellationToken cancellationToken)
    {
        var creation = await _registry.CreateLocalWorldInstanceAsync(
            realm,
            new WorldMapId(map.MapId),
            InstanceKind.Dungeon,
            Godswar.Server.Protocol.PartyProtocol.MaximumMembers,
            cancellationToken);
        if (creation.Status != Godswar.Server.Game.WorldInstances.WorldInstanceRuntimeDirectoryStatus.Created ||
            creation.Runtime?.Descriptor is not { } run)
        {
            return $"{map.Name}: could not open a run ({creation.Status})";
        }

        var (x, z) = map.Landing(_character!.Camp);
        var encounter = false;
        if (ground is not null)
        {
            var member = _registry.DescribeGmRunMember(_session);
            encounter = member is not null && _registry.TryStartTrainingGroundEncounter(
                run.InstanceId,
                kind,
                ushort.MaxValue, // no daily entry is claimed for a GM run
                [member],
                DateTimeOffset.UtcNow,
                Guid.NewGuid(),
                gmRun: true); // no reward rows, no Warrior scroll credit
            if (!encounter)
            {
                await RetireFailedLegacyInstanceRuntimeAsync(run);
                return $"{map.Name}: the run's encounter would not start, so the run was closed";
            }
        }

        _registry.RememberGmRun(run.InstanceId, new(_character.Id, map.MapId, encounter, DateTimeOffset.UtcNow));
        bool moved;
        try
        {
            moved = await OperatorTransferAsync(source, run.InstanceId, mapId, x, z, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[gm-tp] transfer into run {run.InstanceId} faulted: {error.Message}");
            moved = false;
        }

        Console.WriteLine(
            $"[gm-tp] run map={map.MapId} instance={run.InstanceId} encounter={encounter} kind={kind} " +
            $"character={_character.Name} moved={moved}");
        if (!moved)
        {
            // As the NPC entry path: never retire a run the session already reached (a late publication fault).
            if (!_registry.IsSessionInWorldInstance(_session, run.InstanceId))
            {
                await RetireFailedLegacyInstanceRuntimeAsync(run);
            }

            return $"{map.Name}: refused (a transfer is already running)";
        }

        return encounter
            ? $"{map.Name}: your own run ({(map.MapId == TitanIslesPolicy.MapId ? kind.ToString()[10..] : "full encounter")}, " +
              "no daily entry used). /leave returns you to your capital"
            : $"{map.Name}: your own run (map and its spawns, no encounter script, no daily entry). " +
              "/leave returns you to your capital";
    }
}
