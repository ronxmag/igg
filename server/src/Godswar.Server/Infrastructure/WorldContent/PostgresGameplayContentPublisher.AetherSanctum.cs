using Godswar.Server.Application.WorldInstances;
using Npgsql;

namespace Godswar.Server.Infrastructure.WorldContent;

// B22 G2 (the admin d36): the Lv170-200 map Aether Sanctum (map 70). Its rows are authored in the mutable source tables
// (stats->>'Generated' = 'b22-g2-aether-sanctum') by Development/batch-2026-11-22/B23-S/sql; the publication step itself
// is the generic authored-map step (PostgresGameplayContentPublisher.AuthoredMap.cs, ENDGAME), unchanged in behaviour.
internal static partial class PostgresGameplayContentPublisher
{
    private const string AetherSanctumPublisher = "server-database-aether-sanctum-v1";
    internal const string AetherSanctumMarker = "b22-g2-aether-sanctum";

    private static Task<GameplayContentPublicationResult> EnsureAetherSanctumExtensionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        GameplayContentPublicationResult current,
        CancellationToken cancellationToken) =>
        EnsureAuthoredMapExtensionAsync(connection, transaction, current, AetherSanctumPolicy.MapId,
            AetherSanctumMarker, AetherSanctumPublisher, "B22 G2 Aether Sanctum", stockSlot: false, cancellationToken);

    // ENDGAME (the admin 26 Nov): the Isles of the Titans (map 41 = the stock Alcatraz_Island slot, a copy of the Cyclades
    // terrain), authored by
    // Development/endgame-instance-2026-11-26/sql (tools/endgame-instance/gen_titan_isles_sql.py).
    private const string TitanIslesPublisher = "server-database-titan-isles-v1";
    internal const string TitanIslesMarker = "endgame-titan-isles";

    private static Task<GameplayContentPublicationResult> EnsureTitanIslesExtensionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        GameplayContentPublicationResult current,
        CancellationToken cancellationToken) =>
        EnsureAuthoredMapExtensionAsync(connection, transaction, current, TitanIslesPolicy.MapId,
            TitanIslesMarker, TitanIslesPublisher, "Isles of the Titans", stockSlot: true, cancellationToken,
            stockSceneKey: "Alcatraz_Island");
}
