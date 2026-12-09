using System.Text.Json.Nodes;
using Npgsql;

namespace Godswar.Server.State;

/// <summary>
/// MONSTER-WORKBENCH (MONSTERS-SPEC step 4, 25 Nov): the server's own stat calculation for a made-up character ("test
/// build"), so the editor never copies the formula. READ-ONLY by construction: one transaction that is always rolled back,
/// in which TEMP tables (ON COMMIT DROP, created with LIKE: no defaults, no sequences, no triggers) shadow the character's
/// own tables for the unqualified names the stat SQL reads. The base character's rows are copied in, the build's changes
/// are applied to the copies, PostgresCharacterRuntimeItemProjectionSql.CalculatedStatsForCharacter runs, and everything
/// is thrown away. Real tables are only read.
/// "same" mode keeps the real ids (the parity gate: it must equal GetCharacterStatsAsync exactly); "build" mode moves the
/// copies to a character id no character can have, so anything not shadowed (the pet tables are read schema-qualified) adds
/// nothing: a test build has no pet. The account stays the base character's (public.accounts is read by its full name).
/// </summary>
internal sealed partial class PostgresGameStore
{
    internal const int PreviewFakeId = -987_654;

    /// <summary>A build item inherits nothing from the row it is merged over: no attributes, sockets, suit or class stones
    /// unless the build names them (the editor sends only what the test build has).</summary>
    private static readonly string CleanItem = "{" + string.Join(", ",
        Enumerable.Range(1, 5).Select(static i => $"\"attribute{i}\": null, \"attribute_level{i}\": null")
            .Concat(Enumerable.Range(1, 6).Select(static i => $"\"holy_socket{i}_effect_id\": null, \"holy_socket{i}_level\": null"))
            .Concat(Enumerable.Range(1, 4).Select(static i => $"\"holy_socket{i}_value\": null"))
            .Append("\"holy_suit_code\": 0, \"holy_socket_count\": 0, \"item_exp\": 0, \"class_attribute1\": null, " +
                    "\"class_attribute2\": null, \"elemental_attribute1\": null, \"elemental_attribute2\": null, \"expires_at\": null")) + "}";

    /// <summary>Tables the stat SQL reads unqualified that belong to one character (shadowed with TEMP copies).</summary>
    internal static readonly string[] PreviewShadowTables =
        ["character_base", "character_items", "character_skills", "character_talents"];

    public async Task<CharacterStats?> PreviewCharacterStatsAsync(
        int accountId, int characterId, JsonObject build, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(build);
        var mode = build["mode"]?.GetValue<string>() ?? "build";
        if (mode is not ("same" or "build")) throw new ArgumentException("mode must be same or build");
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            async Task Exec(string sql, params (string Name, object Value)[] parameters)
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await Exec("SET LOCAL statement_timeout = '8s'");
            foreach (var table in PreviewShadowTables)
                await Exec($"CREATE TEMP TABLE {table} (LIKE public.{table}) ON COMMIT DROP");
            await Exec("INSERT INTO pg_temp.character_base SELECT * FROM public.character_base WHERE id = @c AND account_id = @a",
                ("c", characterId), ("a", accountId));
            foreach (var table in new[] { "character_items", "character_skills", "character_talents" })
                await Exec($"INSERT INTO pg_temp.{table} SELECT * FROM public.{table} WHERE user_id = @c", ("c", characterId));

            var (account, character) = (accountId, characterId);
            if (mode == "build")
            {
                character = PreviewFakeId;
                await Exec("UPDATE pg_temp.character_base SET id = @f", ("f", character));
                // A test build is neutral unless it says otherwise: no donator bonus (the stat SQL joins public.accounts by its
                // full name, so the copy points at an account without one), no learned skills, zodiac level 1, no holy-suit points, base HP/MP 1,500/177. That is what
                // makes the W23 "typical character" come out exactly (MONSTERS-SPEC step 4 parity).
                if (build["neutral"]?.GetValue<bool>() ?? true)
                {
                    await using (var pickAccount = new NpgsqlCommand(
                        "SELECT id FROM public.accounts WHERE coalesce(donator_tier, 0) = 0 OR donator_expires_at <= now() ORDER BY id LIMIT 1",
                        connection, transaction))
                    {
                        if (await pickAccount.ExecuteScalarAsync(cancellationToken) is int plain) account = plain;
                    }
                    // base HP / MP: the game stores 1,500 / 177 for every character at every level (a GM can raise them)
                    await Exec("UPDATE pg_temp.character_base SET \"MaxHP\" = @hp, \"MaxMP\" = @mp, \"curHP\" = @hp, \"curMP\" = @mp",
                        ("hp", Math.Clamp(build["base_hp"]?.GetValue<int>() ?? 1500, 1, int.MaxValue)),
                        ("mp", Math.Clamp(build["base_mp"]?.GetValue<int>() ?? 177, 0, int.MaxValue)));
                    await Exec("UPDATE pg_temp.character_base SET account_id = @a, zodiac_level = @z, holy_suit_points = @h", ("a", account),
                        ("z", (short)Math.Clamp(build["zodiac_level"]?.GetValue<int>() ?? 1, 0, 100)),
                        ("h", Math.Clamp(build["holy_suit_points"]?.GetValue<int>() ?? 0, 0, 1_000_000)));
                    if (build["skills"] is null) await Exec("DELETE FROM pg_temp.character_skills");
                }
                foreach (var table in new[] { "character_items", "character_skills", "character_talents" })
                    await Exec($"UPDATE pg_temp.{table} SET user_id = @f", ("f", character));
                if (build["level"] is JsonNode level)
                    await Exec("UPDATE pg_temp.character_base SET fighter_job_lv = @v", ("v", Math.Clamp(level.GetValue<int>(), 1, 200)));
                if (build["profession"] is JsonNode profession)
                    await Exec("UPDATE pg_temp.character_base SET profession = @v", ("v", (short)Math.Clamp(profession.GetValue<int>(), 0, 7)));
                if (build["skills"] is JsonArray skills)
                {
                    // learned skills (their passives count): replaced by the build's [skill_id, level] pairs
                    await Exec("DELETE FROM pg_temp.character_skills");
                    foreach (var k in skills)
                    {
                        if (k is not JsonArray pair || pair.Count != 2) throw new ArgumentException("skills are [skill_id, level] pairs");
                        await Exec("INSERT INTO pg_temp.character_skills (user_id, skill_id, skill_level, acquired_at, source) " +
                                   "VALUES (@u, @k, @l, now(), 'preview')", ("u", character), ("k", pair[0]!.GetValue<int>()),
                            ("l", (short)Math.Clamp(pair[1]!.GetValue<int>(), 1, 999)));
                    }
                }
                if (build["talents"] is JsonArray talents)
                {
                    await Exec("DELETE FROM pg_temp.character_talents");
                    foreach (var t in talents)
                    {
                        if (t is not JsonArray pair || pair.Count != 2) throw new ArgumentException("talents are [talent_id, rank] pairs");
                        await Exec("INSERT INTO pg_temp.character_talents (user_id, talent_id, rank, updated_at, outbox_revision) " +
                                   "VALUES (@u, @t, @r, now(), 0)", ("u", character), ("t", pair[0]!.GetValue<int>()),
                            ("r", (short)Math.Clamp(pair[1]!.GetValue<int>(), 0, 999)));
                    }
                }
                if (build["equipment"] is JsonArray equipment)
                {
                    // Each given row is merged over the base character's worn row of that slot (or any worn row), so every
                    // column the table needs is present; the whole worn set is replaced (slots not given are empty).
                    await Exec("CREATE TEMP TABLE preview_worn ON COMMIT DROP AS SELECT * FROM pg_temp.character_items WHERE item_location = 0");
                    await Exec("DELETE FROM pg_temp.character_items WHERE item_location = 0");
                    // Compact form (the management port reads at most 4 KB in its first read): "equipment_columns" names the
                    // columns once and each equipment row is an array of values in that order.
                    var columns = build["equipment_columns"] as JsonArray;
                    var n = 0;
                    foreach (var entry in equipment)
                    {
                        var item = entry;
                        if (entry is JsonArray values)
                        {
                            if (columns is null || values.Count != columns.Count)
                                throw new ArgumentException("an equipment array row needs equipment_columns of the same length");
                            var zipped = new JsonObject();
                            for (var c = 0; c < columns.Count; c++)
                                if (values[c] is JsonNode v) zipped[columns[c]!.GetValue<string>()] = v.DeepClone();
                            item = zipped;
                        }
                        if (item is not JsonObject row || row["slot_index"] is null) throw new ArgumentException("each equipment row needs slot_index");
                        await Exec("""
                            INSERT INTO pg_temp.character_items
                            SELECT (jsonb_populate_record(NULL::pg_temp.character_items,
                                coalesce((SELECT to_jsonb(w) FROM preview_worn w WHERE w.slot_index = @s LIMIT 1),
                                         (SELECT to_jsonb(w) FROM preview_worn w ORDER BY w.slot_index LIMIT 1),
                                         (SELECT to_jsonb(i) FROM public.character_items i WHERE i.item_location = 0 LIMIT 1))
                                || @clean::jsonb
                                || @row::jsonb
                                || jsonb_build_object('id', @id, 'user_id', @u, 'item_location', 0, 'slot_index', @s))).*
                            """, ("s", (short)row["slot_index"]!.GetValue<int>()), ("clean", CleanItem), ("row", row.ToJsonString()),
                            ("id", (long)(PreviewFakeId - ++n)), ("u", character));
                    }
                }
            }

            await using var stats = new NpgsqlCommand(PostgresCharacterRuntimeItemProjectionSql.CalculatedStatsForCharacter,
                connection, transaction);
            stats.Parameters.AddWithValue("accountId", account);
            stats.Parameters.AddWithValue("characterId", character);
            AddItemContentRevisionParameter(stats);
            AddGameplayContentRevisionParameter(stats);
            AddPetLearnedSkillRevisionParameter(stats);
            AddHolySpiritBalanceParameters(stats);
            CharacterStats? result = null;
            await using (var reader = await stats.ExecuteReaderAsync(cancellationToken))
                if (await reader.ReadAsync(cancellationToken)) result = CharacterStatsReader.Read(reader);
            return result;
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
    }
}
