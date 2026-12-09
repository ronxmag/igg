using Godswar.Server.Application.Titles;
using Npgsql;
using NpgsqlTypes;

namespace Godswar.Server.State;

/// <summary>TITLE-EXPIRY: one timed title grant still held, with its end date.</summary>
internal readonly record struct TimedTitleGrant(int CharacterId, uint TitleId, DateTimeOffset ExpiresAt);

/// <summary>TITLE-EXPIRY: what one sweep did, and the timed titles of the characters that were online.</summary>
internal sealed record TitleExpirySweep(
    int Stamped,
    IReadOnlyList<(int CharacterId, uint TitleId)> Expired,
    IReadOnlySet<(int CharacterId, uint TitleId)> OnlineEntitled,
    IReadOnlyList<TimedTitleGrant> OnlineTimed);

/// <summary>TITLE-EXPIRY: the shared timed-title store (see <see cref="TitleExpiryPolicy"/>).</summary>
internal interface ITitleExpiryStore
{
    /// <summary>
    /// One transaction: stamp timed grants without a date, delete every grant past its date, then read which of the
    /// every title <paramref name="onlineCharacterIds"/> hold (any table) and their timed titles.
    /// </summary>
    Task<TitleExpirySweep> SweepTimedTitlesAsync(DateTimeOffset now, int battlefieldDays,
        IReadOnlyCollection<int> onlineCharacterIds, CancellationToken cancellationToken = default);

    /// <summary>The timed titles one character holds now (login and after a win).</summary>
    Task<IReadOnlyDictionary<uint, DateTimeOffset>> ReadTimedTitlesAsync(int characterId,
        CancellationToken cancellationToken = default);
}

internal sealed partial class PostgresGameStore : ITitleExpiryStore
{
    private const string TimedTitlesSql = """
        SELECT character_id, title_id, expires_at FROM public.character_title_grants
        WHERE expires_at IS NOT NULL AND character_id = ANY(@characters)
        ORDER BY character_id, title_id;
        """;

    async Task<TitleExpirySweep> ITitleExpiryStore.SweepTimedTitlesAsync(DateTimeOffset now, int battlefieldDays,
        IReadOnlyCollection<int> onlineCharacterIds, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        int stamped;
        await using (var stamp = new NpgsqlCommand(TitleExpiryPolicy.BackfillSql, connection, transaction))
        {
            stamp.Parameters.AddWithValue("now", now);
            stamp.Parameters.AddWithValue("battlefield_days", Math.Max(0, battlefieldDays));
            stamp.Parameters.AddWithValue("troy_days", TitleExpiryPolicy.TroyDays);
            stamp.Parameters.AddWithValue("lelantine_days", TitleExpiryPolicy.LelantineDays);
            stamp.Parameters.AddWithValue("troy_title", TitleExpiryPolicy.TroyTitleId);
            stamp.Parameters.AddWithValue("lelantine_title", TitleExpiryPolicy.HeroOfLelantineTitleId);
            stamped = await stamp.ExecuteNonQueryAsync(cancellationToken);
        }

        var expired = new List<(int CharacterId, uint TitleId)>();
        await using (var expire = new NpgsqlCommand(TitleExpiryPolicy.ExpireSql, connection, transaction))
        {
            expire.Parameters.AddWithValue("now", now);
            await using var reader = await expire.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                expired.Add((reader.GetInt32(0), checked((uint)reader.GetInt32(1))));
            }
        }

        var entitled = new HashSet<(int CharacterId, uint TitleId)>();
        var timed = new List<TimedTitleGrant>();
        if (onlineCharacterIds.Count > 0)
        {
            // Everything the online characters still hold (the entitlement view is a union), so the registry only
            // takes away titles that are really gone, including ones a session missed on an earlier tick.
            await using var held = new NpgsqlCommand(
                "SELECT character_id, title_id FROM public.character_title_entitlements WHERE character_id = ANY(@characters);",
                connection, transaction);
            held.Parameters.Add(new NpgsqlParameter("characters", NpgsqlDbType.Array | NpgsqlDbType.Integer)
                { Value = onlineCharacterIds.ToArray() });
            await using var reader = await held.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                entitled.Add((reader.GetInt32(0), checked((uint)reader.GetInt32(1))));
            }
        }

        if (onlineCharacterIds.Count > 0)
        {
            await using var read = new NpgsqlCommand(TimedTitlesSql, connection, transaction);
            read.Parameters.Add(new NpgsqlParameter("characters", NpgsqlDbType.Array | NpgsqlDbType.Integer)
                { Value = onlineCharacterIds.ToArray() });
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                timed.Add(new TimedTitleGrant(reader.GetInt32(0), checked((uint)reader.GetInt32(1)),
                    reader.GetFieldValue<DateTimeOffset>(2)));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new TitleExpirySweep(stamped, expired, entitled, timed);
    }

    async Task<IReadOnlyDictionary<uint, DateTimeOffset>> ITitleExpiryStore.ReadTimedTitlesAsync(int characterId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var read = new NpgsqlCommand(TimedTitlesSql, connection);
        read.Parameters.Add(new NpgsqlParameter("characters", NpgsqlDbType.Array | NpgsqlDbType.Integer)
            { Value = new[] { characterId } });
        var result = new Dictionary<uint, DateTimeOffset>();
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[checked((uint)reader.GetInt32(1))] = reader.GetFieldValue<DateTimeOffset>(2);
        }

        return result;
    }
}
