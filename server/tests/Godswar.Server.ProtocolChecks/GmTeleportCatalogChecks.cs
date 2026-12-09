using Godswar.Server.Application.Operators;
using Godswar.Server.Application.Troy;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// GM-TELEPORT: the GM map list. The generated landings for feature maps must stay equal to the server constants the
// generator copied them from (Development/gm-teleport-2026-11-26/tools/build_gm_maps.py FEATURE), maps the client
// cannot load are never listed, and every instance row is an exact-instance map.
internal static class GmTeleportCatalogChecks
{
    public const string CheckName = "GM teleport: map list landings equal the feature arrivals, no unloadable map, instances flagged";

    public static Task RunAsync()
    {
        var all = GmTeleportCatalog.All;
        Check.Equal(all.Count, all.Select(static m => m.MapId).Distinct().Count(), "map ids are unique");
        Check.True(all.Count >= 40, "the list covers the world (40+ maps)");
        foreach (var map in all)
        {
            Check.True(map.MapId is >= 0 and <= 70 or >= 200 and <= 210, $"{map.MapId} is a client map slot");
            Check.True(map.MapId is not (>= 47 and <= 55 or >= 58 and <= 67),
                $"{map.MapId}: the client has no terrain for the Colosseum copies");
            Check.Equal(DynamicDungeonContentMapPolicy.IsDynamicDungeonMap(map.MapId), map.IsInstance,
                $"{map.MapId} {map.Name}: instance flag = exact-instance map");
            Check.True(float.IsFinite(map.SpartaX) && float.IsFinite(map.SpartaZ) &&
                       float.IsFinite(map.AthensX) && float.IsFinite(map.AthensZ) &&
                       MathF.Abs(map.SpartaX) < 256 && MathF.Abs(map.SpartaZ) <= 256 &&
                       MathF.Abs(map.AthensX) < 256 && MathF.Abs(map.AthensZ) <= 256,
                $"{map.MapId}: landing inside the 512 x 512 map");
            Check.True(map.Name.Length is > 0 and <= 28 && map.Name.All(static c => c is >= ' ' and <= '~'),
                $"{map.MapId}: plain ASCII name for the GM window");
        }

        Same(0, GameDefaults.StartingPositionX, GameDefaults.StartingPositionZ, "Sparta start point");
        Same(1, CursedLandTransportProtocol.AthensHome.X, CursedLandTransportProtocol.AthensHome.Z, "Athens home");
        Same(29, CursedLandTransportProtocol.Arrival.X, CursedLandTransportProtocol.Arrival.Z, "Cursed Land arrival");
        Same(30, HeraLabyrinthProtocol.Arrival.X, HeraLabyrinthProtocol.Arrival.Z, "Hera (Cyclades)");
        Same(31, HeraLabyrinthProtocol.Arrival.X, HeraLabyrinthProtocol.Arrival.Z, "Hera (Dodecanese)");
        Same(40, PansLabyrinthProtocol.Arrival.X, PansLabyrinthProtocol.Arrival.Z, "Pan's Labyrinth");
        Same(41, TitanIslesPolicy.Arrival.X, TitanIslesPolicy.Arrival.Z, "Isles of the Titans");
        Same(44, TroyEvent.ArrivalX, TroyEvent.ArrivalZ, "Troy");
        Same(45, RomanceIslandProtocol.Arrival.X, RomanceIslandProtocol.Arrival.Z, "Romance Island");
        Same(57, DuelArenaCapturedLayout.UpperArrivalX, DuelArenaCapturedLayout.UpperArrivalZ, "Duel Arena");
        Same(70, AetherSanctumPolicy.ArrivalX, AetherSanctumPolicy.ArrivalZ, "Aether Sanctum");
        Same(208, InstanceCallerProtocol.HarborAttackArrivalX, InstanceCallerProtocol.HarborAttackArrivalZ, "Bay 1");
        Same(209, InstanceCallerProtocol.HarborAttackArrivalX, InstanceCallerProtocol.HarborAttackArrivalZ, "Bay 2");
        Same(210, InstanceCallerProtocol.HeraclesTrialArrivalX, InstanceCallerProtocol.HeraclesTrialArrivalZ, "Heracles");
        foreach (var warrior in new short[] { 201, 202, 203, 206 })
        {
            Same(warrior, WarriorTrainingGroundPolicy.ArrivalX, WarriorTrainingGroundPolicy.ArrivalZ, "Warriors' ground");
        }

        Camps(25, EventDestinationsProtocol.TreasureLandArrival(0), EventDestinationsProtocol.TreasureLandArrival(1),
            "Treasure Land");
        Camps(32, EventDestinationsProtocol.SicilyArrival(0), EventDestinationsProtocol.SicilyArrival(1), "Sicily");
        Camps(42, LelantineFarmProtocol.Arrival(athenian: false), LelantineFarmProtocol.Arrival(athenian: true),
            "Lelantine Farm");
        Camps(68, ParnassusProtocol.Arrival(0), ParnassusProtocol.Arrival(1), "Parnassus");
        Check.True(InstanceCallerProtocol.TryResolveInvitedInstance(InstanceCallerProtocol.AtlantisClientSceneId,
            out var atlantis), "Atlantis destination resolves");
        Same(205, atlantis.TargetX, atlantis.TargetZ, "Atlantis");
        Check.True(InstanceCallerProtocol.TryResolveInvitedInstance(InstanceCallerProtocol.WonderlandClientSceneId,
            out var wonderland), "Wonderland destination resolves");
        Same(207, wonderland.TargetX, wonderland.TargetZ, "Wonderland");

        // Every training-ground map a GM can open starts at the ground's own arrival.
        foreach (var map in all.Where(static m => m.IsInstance))
        {
            if (TrainingGroundPolicy.TryGetGround(map.MapId, out var ground) && map.MapId != TitanIslesPolicy.MapId)
            {
                Same(map.MapId, ground.ArrivalX, ground.ArrivalZ, $"{ground.Key} ground arrival");
            }
        }

        // Lookups the GM window and typed commands use.
        Check.Equal((short)41, GmTeleportCatalog.Resolve("41").Map?.MapId ?? -1, "/tp 41");
        Check.Equal((short)44, GmTeleportCatalog.Resolve("troy").Map?.MapId ?? -1, "/tp troy (any case)");
        Check.Equal((short)0, GmTeleportCatalog.Resolve("Sparta").Map?.MapId ?? -1, "exact name wins over Sparta's Suburb");
        Check.True(GmTeleportCatalog.Resolve("Warriors").Map is null &&
                   GmTeleportCatalog.Resolve("Warriors").Ambiguous.Count == 4, "an ambiguous name lists the choices");
        Check.True(GmTeleportCatalog.Resolve("50").Map is null, "/tp 50: a Colosseum copy is not in the list");
        Check.True(GmTeleportCatalog.Resolve("").Map is null, "empty text resolves nothing");

        Check.True(GmPowerPolicy.IsKnown(GmPowerPolicy.CommandKey("/maps")), "/maps has a catalogued power");
        Check.True(GmPowerPolicy.IsKnown(GmPowerPolicy.CommandKey("/tp")), "/tp has a catalogued power");
        return Task.CompletedTask;
    }

    private static void Same(short mapId, float x, float z, string what)
    {
        Check.True(GmTeleportCatalog.TryFind(mapId, out var map), $"{mapId} ({what}) is listed");
        Check.True(Near(map.SpartaX, x) && Near(map.SpartaZ, z) && Near(map.AthensX, x) && Near(map.AthensZ, z),
            $"{mapId} {what}: landing ({map.SpartaX},{map.SpartaZ}) = server ({x},{z})");
    }

    private static void Camps(short mapId, (float X, float Z) sparta, (float X, float Z) athens, string what)
    {
        Check.True(GmTeleportCatalog.TryFind(mapId, out var map), $"{mapId} ({what}) is listed");
        Check.True(Near(map.SpartaX, sparta.X) && Near(map.SpartaZ, sparta.Z), $"{mapId} {what}: Sparta landing");
        Check.True(Near(map.AthensX, athens.X) && Near(map.AthensZ, athens.Z), $"{mapId} {what}: Athens landing");
    }

    private static bool Near(float a, float b) => MathF.Abs(a - b) < 0.05f;
}
