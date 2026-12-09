using Godswar.Server.Application.WorldInstances;
using Npgsql;

namespace Godswar.Server.Infrastructure.WorldContent;

// HEMLOCK (the admin 28 Nov): Hemlock Island (map 43 = the stock Guardwa2 slot, a copy of the Cyclades terrain), authored by
// Development/hemlock-instance-2026-11-28/sql (tools/hemlock-instance/gen_hemlock_sql.py). The step is the generic
// authored-map step, exactly as the Isles of the Titans use it for map 41: with the stock row (nothing authored) the
// revision is unchanged, so this build publishes nothing new until the SQL has run.
internal static partial class PostgresGameplayContentPublisher
{
    private const string HemlockIslePublisher = "server-database-hemlock-isle-v1";
    internal const string HemlockIsleMarker = "hemlock-isle";

    private static Task<GameplayContentPublicationResult> EnsureHemlockIsleExtensionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        GameplayContentPublicationResult current,
        CancellationToken cancellationToken) =>
        EnsureAuthoredMapExtensionAsync(connection, transaction, current, HemlockIslePolicy.MapId,
            HemlockIsleMarker, HemlockIslePublisher, "Hemlock Island", stockSlot: true, cancellationToken,
            stockSceneKey: HemlockIslePolicy.StockSceneKey);
}
