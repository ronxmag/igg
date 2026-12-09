using Godswar.Server.Application.Gates;
using Godswar.Server.Application.Rates;

namespace Godswar.Server.Application.North;

// DELPHI-THEBES (the admin 26 Nov: "161,224 in delphi forest has an unused transporter, link this to thebes and look for a good
// spot in thebes to add a transporter to delphi forest - but locked to lv 140 and above").
// The "transporter" at Delphi Forest (161,224) is the client's walk-in portal ring scene_transport_01 at (161.0, 225.8)
// (client Map/Oracle_of_Delphi_All.hmp static object), not an NPC. Thebes has the matching ring at (-172.5, -223.9)
// (Map/Thebes_All.hmp). The 2008 server paired them (Scene/Oracle_of_Delphi_All/Convey.ini Convey02 -> Thebes_All and
// Scene/Thebes_All/Convey.ini Convey01 -> Oracle_of_Delphi_All); the reborn topology has no 20 <-> 9 link, so both rings
// do nothing on live. This re-opens the pair behind one hot switch, Thebes -> Delphi Forest at Lv140+ (gate
// portal.thebes_delphi, editable on the Gates page). Arrivals are GENERATED: walkable cells (client block plane) more than
// the 6-unit trigger radius from the other ring, so a player does not bounce straight back.
internal static class DelphiThebesPortals
{
    public const string SwitchKey = "travel.delphi_thebes_portals";
    public const string GateKey = "portal.thebes_delphi";
    public const int ThebesToDelphiMinimumLevel = 140;
    public const short DelphiForestMapId = 20;
    public const short ThebesMapId = 9;

    /// <summary>How often one player is told the level line while standing in the Thebes ring.</summary>
    public static readonly TimeSpan RefusalNoteInterval = TimeSpan.FromSeconds(10);

    internal readonly record struct Portal(short MapId, float X, float Z, short TargetMapId, float ArrivalX, float ArrivalZ,
        int MinimumLevel, string Name);

    /// <summary>Delphi Forest ring -> Thebes (no level), Thebes ring -> Delphi Forest (Lv140+).</summary>
    public static IReadOnlyList<Portal> Portals { get; } =
    [
        new(DelphiForestMapId, 161.0f, 225.8f, ThebesMapId, -170f, -214f, 1, "Thebes"),
        new(ThebesMapId, -172.5f, -223.9f, DelphiForestMapId, 161f, 212f, ThebesToDelphiMinimumLevel, "Delphi Forest")
    ];

    public static bool IsEnabled => ServerRates.Current.Absolute(SwitchKey) == 1;

    public static string LevelNote(int minimum) => $"You need to be level {minimum} or higher to enter Delphi Forest.";

    public const string ClosedNote = "The portal to Delphi Forest is closed now.";

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(SwitchKey, NorthRateDefinitions.NorthCategory, "Delphi Forest - Thebes portal rings", "0/1", ServerRateKind.Absolute,
            0m, 0m, 1m, 1m, 1,
            "Application/North/DelphiThebesPortals.cs",
            "Opens the two unused portal rings between Delphi Forest (161,226) and Thebes (-172,-224). On: walking " +
            "into the Delphi Forest ring goes to Thebes, and the Thebes ring goes to Delphi Forest for level 140 and " +
            "up (the level is on the Gates page, 'Thebes portal to Delphi Forest'). Off: both rings do nothing, as " +
            "before.")
    ];

    public static GateDefinition Gate { get; } = new(GateKey, "Transporter", "Thebes portal to Delphi Forest (map 20)",
        "walk-in ring at Thebes (-172,-224) (travel.delphi_thebes_portals = 1)", ThebesToDelphiMinimumLevel,
        GateCatalog.LevelCap, null, "always (while travel.delphi_thebes_portals = 1)", false, true,
        "none (server note)", "the admin 26 Nov: Lv140 and above. The Delphi Forest ring to Thebes has no level.");

    /// <summary>The ring a walked segment passes within <paramref name="radius"/> of, on <paramref name="mapId"/>.</summary>
    public static bool TryResolve(short mapId, float startX, float startZ, float endX, float endZ, float radius,
        out Portal portal)
    {
        portal = default;
        if (!float.IsFinite(startX) || !float.IsFinite(startZ) || !float.IsFinite(endX) || !float.IsFinite(endZ) ||
            !(radius > 0f))
        {
            return false;
        }

        var radiusSquared = (double)radius * radius;
        foreach (var candidate in Portals)
        {
            if (candidate.MapId == mapId &&
                DistanceToSegmentSquared(candidate.X, candidate.Z, startX, startZ, endX, endZ) <= radiusSquared)
            {
                portal = candidate;
                return true;
            }
        }

        return false;
    }

    private static double DistanceToSegmentSquared(float px, float pz, float sx, float sz, float ex, float ez)
    {
        double dx = ex - sx, dz = ez - sz;
        var lengthSquared = dx * dx + dz * dz;
        var t = lengthSquared <= 0 ? 0 : Math.Clamp(((px - sx) * dx + (pz - sz) * dz) / lengthSquared, 0, 1);
        double cx = sx + t * dx - px, cz = sz + t * dz - pz;
        return cx * cx + cz * cz;
    }
}
