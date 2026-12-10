using System.Collections.Frozen;
using Godswar.Server.State;

namespace Godswar.Server.Game;

// SAFE-ZONES-DB (the admin 8 Dec 2026, request L: "for each of the data points i want to be able to manipulate it in a gui
// way", safe zones included). The PvP safe rectangles and arrival circles used to be compiled; they now come from
// public.pvp_safe_areas and public.pvp_arrival_safe_points (migration 20261208_266, seeded with exactly the compiled
// values), re-read every 15 s by Infrastructure/Rates/PvpSafeZoneRuntime.cs. A table that is missing or has no rows keeps
// the compiled values (MapTemplateSeeds.SafeAreas, FactionPvpZones.ArrivalPoints), so nothing changes on day one and a
// database without the migration behaves exactly as before. Switched-off rows count as rows (they just protect nothing).

/// <summary>SAFE-ZONES-DB: one safe rectangle, in the client's orientation (x1 &lt; x2, z2 &lt; z1).</summary>
internal readonly record struct PvpSafeRect(float X1, float Z1, float X2, float Z2, short? Attribute);

/// <summary>SAFE-ZONES-DB: one arrival circle centre; <see cref="Radius"/> null = the pvp.arrival_safe_radius rate.</summary>
internal readonly record struct PvpArrivalPoint(float X, float Z, decimal? Radius);

/// <summary>SAFE-ZONES-DB: the safe rectangles and arrival circles the server enforces now.</summary>
internal sealed record PvpSafeZoneSnapshot(
    FrozenDictionary<short, PvpSafeRect[]> Rects,
    FrozenDictionary<short, PvpArrivalPoint[]> Points,
    string RectSource,
    string PointSource)
{
    public static PvpSafeZoneSnapshot Compiled { get; } = new(CompiledRects(), CompiledPoints(), "compiled", "compiled");

    public static FrozenDictionary<short, PvpSafeRect[]> CompiledRects() =>
        MapTemplateSeeds.SafeAreas
            .GroupBy(static area => area.MapId)
            .ToFrozenDictionary(
                static group => group.Key,
                static group => group
                    .OrderBy(static area => area.AreaIndex)
                    .Select(static area => new PvpSafeRect(area.X1, area.Z1, area.X2, area.Z2, area.Attribute))
                    .ToArray());

    public static FrozenDictionary<short, PvpArrivalPoint[]> CompiledPoints() =>
        FactionPvpZones.ArrivalPoints.ToFrozenDictionary(
            static pair => pair.Key,
            static pair => pair.Value.Select(static p => new PvpArrivalPoint(p.X, p.Z, null)).ToArray());

    /// <summary>
    /// Builds a snapshot from database rows (enabled rows only). <paramref name="rects"/> / <paramref name="points"/>
    /// null = that table is missing or empty: its compiled values stay.
    /// </summary>
    public static PvpSafeZoneSnapshot From(
        IReadOnlyList<(short MapId, short Index, PvpSafeRect Rect, bool Enabled)>? rects,
        IReadOnlyList<(short MapId, short Index, PvpArrivalPoint Point, bool Enabled)>? points)
    {
        var r = rects is null
            ? Compiled.Rects
            : rects.Where(static row => row.Enabled && IsValid(row.Rect))
                .GroupBy(static row => row.MapId)
                .ToFrozenDictionary(
                    static group => group.Key,
                    static group => group.OrderBy(static row => row.Index).Select(static row => row.Rect).ToArray());
        var p = points is null
            ? Compiled.Points
            : points.Where(static row => row.Enabled && IsValid(row.Point))
                .GroupBy(static row => row.MapId)
                .ToFrozenDictionary(
                    static group => group.Key,
                    static group => group.OrderBy(static row => row.Index).Select(static row => row.Point).ToArray());
        return new PvpSafeZoneSnapshot(r, p, rects is null ? "compiled" : "database", points is null ? "compiled" : "database");
    }

    /// <summary>A row the containment test can use (the table's CHECKs say the same; a hand-made row is skipped).</summary>
    public static bool IsValid(PvpSafeRect rect) =>
        float.IsFinite(rect.X1) && float.IsFinite(rect.Z1) && float.IsFinite(rect.X2) && float.IsFinite(rect.Z2) &&
        rect.X1 < rect.X2 && rect.Z2 < rect.Z1;

    public static bool IsValid(PvpArrivalPoint point) =>
        float.IsFinite(point.X) && float.IsFinite(point.Z) && point.Radius is null or (>= 0m and <= 40m);

    public int RectCount => Rects.Values.Sum(static list => list.Length);

    public int PointCount => Points.Values.Sum(static list => list.Length);
}

/// <summary>SAFE-ZONES-DB: process-wide handle on the safe zones (compiled until the runtime installs the database's).</summary>
internal static class PvpSafeZones
{
    private static PvpSafeZoneSnapshot _current = PvpSafeZoneSnapshot.Compiled;

    public static PvpSafeZoneSnapshot Current => Volatile.Read(ref _current);

    public static void Install(PvpSafeZoneSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Volatile.Write(ref _current, snapshot);
    }

    /// <summary>Back to the compiled values (checks, and a database that lost both tables).</summary>
    public static void Reset() => Install(PvpSafeZoneSnapshot.Compiled);
}
