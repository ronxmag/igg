using Godswar.Server.State;

namespace Godswar.Server.Game;

// GM-TELEPORT (the admin 26 Nov: "Improve GM menu and allow list of maps to teleport to, can click on instances open and
// teleporting to"): the maps /maps lists and /tp accepts. The rows are generated (GmTeleportCatalog.Generated.cs) from
// the client's map list and the game's own landing data, each landing checked clear of walls in the client's block
// plane; GmTeleportCatalogChecks keeps the feature arrivals equal to the server constants they were copied from.
// Maps left out: the 19 Colosseum copies the client has no terrain for, and 12 unused slots with no landing data
// (Development/gm-teleport-2026-11-26/LANDING-CHECK.txt).
internal enum GmTeleportCategory : byte
{
    City,
    South,
    North,
    Event,
    Battle,
    Special,
    Instance
}

internal sealed record GmTeleportMap(
    short MapId,
    string Name,
    GmTeleportCategory Category,
    float SpartaX,
    float SpartaZ,
    float AthensX,
    float AthensZ,
    string Source)
{
    public bool IsInstance => Category == GmTeleportCategory.Instance;

    public (float X, float Z) Landing(byte camp) =>
        camp == GameDefaults.SpartaCamp ? (SpartaX, SpartaZ) : (AthensX, AthensZ);
}

internal static partial class GmTeleportCatalog
{
    public const int MaximumGmRuns = 8;

    public static IReadOnlyList<GmTeleportMap> All => Generated;

    public static bool TryFind(int mapId, out GmTeleportMap map)
    {
        foreach (var candidate in Generated)
        {
            if (candidate.MapId == mapId)
            {
                map = candidate;
                return true;
            }
        }

        map = null!;
        return false;
    }

    /// <summary>A map id, or a name: an exact name first, then the only name that contains the text.</summary>
    public static GmTeleportLookup Resolve(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
        {
            return new(null, []);
        }

        if (int.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var id))
        {
            return TryFind(id, out var byId) ? new(byId, []) : new(null, []);
        }

        var exact = Generated.FirstOrDefault(map => map.Name.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return new(exact, []);
        }

        var matches = Generated
            .Where(map => map.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return matches.Length == 1 ? new(matches[0], []) : new(null, matches);
    }

    public static IEnumerable<string> DescribeLines(GmTeleportCategory? only = null) =>
        Generated
            .Where(map => only is null || map.Category == only)
            .GroupBy(static map => map.Category)
            .OrderBy(static group => group.Key)
            .Select(static group =>
                $"{group.Key}: " + string.Join(", ", group.Select(static map => $"{map.MapId} {map.Name}")));
}

internal readonly record struct GmTeleportLookup(GmTeleportMap? Map, IReadOnlyList<GmTeleportMap> Ambiguous);
