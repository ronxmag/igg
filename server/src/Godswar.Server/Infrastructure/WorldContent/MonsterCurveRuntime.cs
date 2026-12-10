using System.Text.Json;
using Godswar.Server.Application.World;
using Npgsql;

namespace Godswar.Server.Infrastructure.WorldContent;

/// <summary>
/// MONSTER-CURVES: hot reload of <c>public.monster_curves</c> AND of the GM monster tables (<c>gm_monster_spawns</c>,
/// <c>gm_monster_spawn_edits</c>, <c>gm_monster_attributes</c>, <c>w25_suggested_attack</c>) - lead decision 5, 25 Nov.
/// Read at start-up, then every 10 s when a fingerprint of those tables changed, or at once on the loopback management
/// <c>POST /monsters/reload</c> (the editor's staged layer calls it after each push). A load that fails or a snapshot that
/// fails validation is refused and the last good one is kept, so a bad row can never reach a spawn.
/// What a reload changes: attack / defence / ratings at the next hit, HP at the next respawn (or the next instance entry);
/// spawn positions, enabled and brand-new GM spawns still at the next map build (a gw251 restart for open-world maps).
/// </summary>
internal static class MonsterCurveRuntime
{
    private const string UndefinedTableSqlState = "42P01";
    private const int MaximumCurveRows = 5_000;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _connectionString;
    private static NpgsqlDataSource? _dataSource;
    private static string _fingerprint = string.Empty;
    private static string _refusedFingerprint = string.Empty;
    private static long _reloads;
    private static string _lastError = string.Empty;

    /// <summary>The management hook (<c>POST /monsters/reload</c>): request body -> (HTTP status, JSON).</summary>
    public static Func<ReadOnlyMemory<byte>, CancellationToken, Task<(int Status, string Json)>>? ReloadHook { get; private set; }

    /// <summary>What reloads hot (listed in /admin/capabilities as monsterReload.families); everything else needs a restart.</summary>
    public static readonly string[] HotFamilies = ["attributes", "curves"];

    private static string _contentRevision = "unloaded";

    /// <summary>The management describe hook (<c>GET /monsters/curves</c>).</summary>
    public static Func<string>? DescribeHook { get; private set; }

    // Cheap change signal for the 10 s poll (about 1 ms): row counts (inserts / deletes at once) plus PostgreSQL's
    // cumulative write counters (updates, flushed by the writing session within seconds). POST /monsters/reload always
    // re-reads everything, so the poll is only the backstop.
    internal const string FingerprintSql = """
        SELECT concat_ws('|',
          (SELECT count(*) FROM public.monster_curves),
          (SELECT CASE WHEN to_regclass('public.monster_template_percent') IS NULL THEN -1 ELSE
             (SELECT count(*) FROM public.monster_template_percent) END),
          (SELECT count(*) FROM public.gm_monster_attributes),
          (SELECT count(*) FROM public.gm_monster_spawn_edits),
          (SELECT count(*) FROM public.gm_monster_spawns),
          (SELECT coalesce(string_agg(relname || ':' || (n_tup_ins + n_tup_upd + n_tup_del + n_tup_hot_upd), ',' ORDER BY relname), '')
             FROM pg_stat_user_tables
            WHERE schemaname = 'public' AND relname IN ('monster_curves', 'monster_template_percent', 'gm_monster_attributes', 'gm_monster_spawn_edits',
                  'gm_monster_spawns', 'w25_suggested_attack')))
        """;

    /// <summary>Loads the curves at start-up (the override snapshot is loaded by the bootstrap). Never fails start-up.</summary>
    public static async Task InitializeAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        _connectionString = connectionString;
        _dataSource ??= NpgsqlDataSource.Create(connectionString);
        ReloadHook = ReloadForManagementAsync;
        DescribeHook = Describe;
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            var curves = await ReadCurvesAsync(connection, cancellationToken);
            MonsterTemplatePercent.Install(await ReadTemplatePercentsAsync(connection, cancellationToken));   // E4
            MonsterCurves.Install(curves);
            _fingerprint = await FingerprintAsync(connection, cancellationToken);
            _contentRevision = await ContentRevisionAsync(connection, curves, cancellationToken);
            Console.WriteLine($"[monster-curves] loaded curves={MonsterCurves.Current.Count} revision={MonsterCurves.Current.Revision}");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _lastError = error.Message;
            Console.WriteLine($"[monster-curves] start-up load failed; no curves (every monster unchanged): {error.GetType().Name}: {error.Message}");
        }
    }

    public static async Task RunAsync(CancellationToken cancellationToken)
    {
        if (_connectionString is null) return;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, cancellationToken);
                await ReloadAsync("poll", force: false, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                _lastError = error.Message;
                Console.WriteLine($"[monster-curves] reload failed; keeping the last good curves and overrides: {error.GetType().Name}: {error.Message}");
            }
        }
    }

    // Big batch contract (25 Nov): body {"actor","reason","changeId","maps":[int]} (all optional);
    // 200 {"ok":true,"revision","maps","families","appliedAt","notes"}; 409 = a reload is running; 422 = invalid content
    // (the last good data stays live); 400 = a bad request; 503 = the database could not be read.
    private static async Task<(int Status, string Json)> ReloadForManagementAsync(ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken)
    {
        string actor = "", reason = "", changeId = "";
        var maps = new List<int>();
        if (!body.IsEmpty)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return Failure(400, "bad_request", "The body must be a JSON object.");
                string Text(string name, int max)
                {
                    if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return "";
                    if (value.ValueKind != JsonValueKind.String) throw new FormatException($"{name} must be text");
                    var text = value.GetString() ?? "";
                    return text.Length <= max ? text : throw new FormatException($"{name} is longer than {max} characters");
                }
                actor = Text("actor", 64);
                reason = Text("reason", 200);
                changeId = Text("changeId", 64);
                if (root.TryGetProperty("maps", out var list) && list.ValueKind != JsonValueKind.Null)
                {
                    if (list.ValueKind != JsonValueKind.Array) throw new FormatException("maps must be a list of map numbers");
                    foreach (var item in list.EnumerateArray())
                    {
                        if (!item.TryGetInt32(out var map) || map is < 0 or > 255) throw new FormatException("maps holds a value outside 0-255");
                        if (!maps.Contains(map)) maps.Add(map);
                    }
                }
            }
            catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
            {
                return Failure(400, "bad_request", error.Message);
            }
        }

        if (!await Gate.WaitAsync(0, cancellationToken))
            return Failure(409, "busy", "A monster reload is already running. Try again in a few seconds.");
        try
        {
            var who = $"actor={Clean(actor)} change={Clean(changeId)} reason={Clean(reason)}";
            try
            {
                await LoadAndInstallLockedAsync("management " + who, cancellationToken);
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or FormatException)
            {
                _lastError = error.Message;
                Console.WriteLine($"[monster-curves] management reload refused ({who}); the last good data stays live: {error.Message}");
                return Failure(422, "invalid_content", "The monster data in the database was not loaded: " + error.Message.TrimEnd('.') +
                    ". The game keeps the last good monster data.");
            }
            catch (Exception error) when (error is NpgsqlException or TimeoutException)
            {
                _lastError = error.Message;
                return Failure(503, "unavailable", "The game server could not read the monster tables: " + error.Message);
            }
            return (200, JsonSerializer.Serialize(new
            {
                ok = true,
                revision = _contentRevision,
                maps,
                families = HotFamilies,
                appliedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
                notes = new[]
                {
                    maps.Count == 0 ? "Every map was reloaded." : "Every map was reloaded (the tables are read whole); the maps you named are included.",
                    "Attack, defence and ratings apply at the next hit; an HP curve at each monster's next respawn (Atlantis and Wonderland at the next entry).",
                    "Spawn positions, enabled spawns, spawn HP edits, new GM spawns, loot, Medusa rules and tiers still need a restart."
                }
            }));
        }
        finally
        {
            Gate.Release();
        }
    }

    private static (int, string) Failure(int status, string code, string message) =>
        (status, JsonSerializer.Serialize(new { ok = false, error = code, message }));

    private static string Clean(string text) => text.Length == 0 ? "-" : text.Replace('\n', ' ').Replace('\r', ' ');

    /// <summary>Re-reads curves and overrides when forced or when the fingerprint moved. True when something was installed.</summary>
    internal static async Task<bool> ReloadAsync(string why, bool force, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var dataSource = _dataSource ?? throw new InvalidOperationException("The monster curve runtime is not initialised.");
            string fingerprint;
            await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
                fingerprint = await FingerprintAsync(connection, cancellationToken);
            // A refused state is reported once, not on every poll; the next change (or a forced reload) tries again.
            if (!force && (fingerprint == _fingerprint || fingerprint == _refusedFingerprint)) return false;
            try
            {
                await LoadAndInstallLockedAsync(why, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _refusedFingerprint = fingerprint;
                throw;
            }
            return true;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Reads, validates and installs curves and overrides (both or neither). The caller holds <see cref="Gate"/>.</summary>
    private static async Task LoadAndInstallLockedAsync(string why, CancellationToken cancellationToken)
    {
        var connectionString = _connectionString ?? throw new InvalidOperationException("The monster curve runtime is not initialised.");
        var dataSource = _dataSource ?? throw new InvalidOperationException("The monster curve runtime is not initialised.");
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var fingerprint = await FingerprintAsync(connection, cancellationToken);
        var curves = await ReadCurvesAsync(connection, cancellationToken);
        var templatePercents = await ReadTemplatePercentsAsync(connection, cancellationToken);   // E4
        var overrides = await PostgresMonsterOverrideSnapshotReader.LoadAsync(connectionString, cancellationToken);
        MonsterTemplatePercent.Install(templatePercents);   // before the revision, which includes it
        var revision = await ContentRevisionAsync(connection, curves, cancellationToken);
        MonsterCurves.Install(curves);
        MonsterOverrideCatalog.Install(overrides);
        _fingerprint = fingerprint;
        _refusedFingerprint = string.Empty;
        _contentRevision = revision;
        _lastError = string.Empty;
        Interlocked.Increment(ref _reloads);
        Console.WriteLine(
            $"[monster-curves] {why} reload: revision={revision} curves={curves.Count} curve-revision={curves.Revision} " +
            $"edits={overrides.Edits.Count} template-attributes={overrides.TemplateAttributes.Count} gm-spawns={overrides.Spawns.Count}");
    }

    // The revision of the monster content now live: a hash of the curves and the GM monster tables' contents (not of
    // timestamps or counters), so two reloads with no data change answer the same revision (contract: idempotent).
    private const string ContentHashSql = """
        SELECT md5(concat_ws('|',
          (SELECT md5(coalesce(string_agg(a::text, ',' ORDER BY a.map_id, a.template_key), '')) FROM
             (SELECT map_id, template_key, level, current_health, maximum_health, physical_attack, magic_attack, physical_defense,
                     magic_defense, hit, dodge, critical, critical_resistance, note, updated_by FROM public.gm_monster_attributes) a),
          (SELECT md5(coalesce(string_agg(e::text, ',' ORDER BY e.map_id, e.object_id), '')) FROM
             (SELECT map_id, object_id, enabled, pos_x, pos_z, facing, level, maximum_health, current_health, physical_attack,
                     magic_attack, physical_defense, magic_defense, hit, dodge, critical, critical_resistance FROM public.gm_monster_spawn_edits) e),
          (SELECT md5(coalesce(string_agg(s.id || ':' || s.enabled || ':' || md5(s.clear_bytes), ',' ORDER BY s.id), '')) FROM public.gm_monster_spawns s)))
        """;

    private static async Task<string> ContentRevisionAsync(NpgsqlConnection connection, MonsterCurveSet curves,
        CancellationToken cancellationToken)
    {
        string tables;
        try
        {
            await using var command = new NpgsqlCommand(ContentHashSql, connection);
            tables = (string?)await command.ExecuteScalarAsync(cancellationToken) ?? "";
        }
        catch (PostgresException error) when (error.SqlState == UndefinedTableSqlState)
        {
            tables = "absent";
        }
        // E4: the per-monster percents count too (installed just before this is worked out)
        var percents = string.Join(",", MonsterTemplatePercentRows());
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(curves.Revision + "|" + tables + "|" + percents)))[..16].ToLowerInvariant();
    }

    private static IEnumerable<string> MonsterTemplatePercentRows() => MonsterTemplatePercent.Snapshot
        .OrderBy(static r => r.Key.Map).ThenBy(static r => r.Key.Template, StringComparer.Ordinal).ThenBy(static r => r.Key.Stat, StringComparer.Ordinal)
        .Select(static r => $"{r.Key.Map}:{r.Key.Template}:{r.Key.Stat}={r.Value}");

    private static async Task<string> FingerprintAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new NpgsqlCommand(FingerprintSql, connection);
            return (string?)await command.ExecuteScalarAsync(cancellationToken) ?? string.Empty;
        }
        catch (PostgresException error) when (error.SqlState == UndefinedTableSqlState)
        {
            return "absent";
        }
    }

    /// <summary>E4: the hand-edit percents of the code-built maps (empty before migration 250).</summary>
    internal static async Task<Dictionary<(short Map, string Template, string Stat), decimal>> ReadTemplatePercentsAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var rows = new Dictionary<(short, string, string), decimal>();
        await using (var exists = new NpgsqlCommand("SELECT to_regclass('public.monster_template_percent') IS NOT NULL", connection))
            if (await exists.ExecuteScalarAsync(cancellationToken) is not true) return rows;
        await using var command = new NpgsqlCommand(
            "SELECT map_id, template_key, stat, percent FROM public.monster_template_percent ORDER BY 1, 2, 3", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows[(reader.GetInt16(0), reader.GetString(1), reader.GetString(2))] = reader.GetDecimal(3);
        return rows;
    }

    internal static async Task<MonsterCurveSet> ReadCurvesAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var rows = new List<(short Map, string Group, string Stat, string Points)>();
        try
        {
            await using var command = new NpgsqlCommand(
                "SELECT map_id, grp, stat, points::text FROM public.monster_curves ORDER BY map_id, grp, stat LIMIT @limit", connection);
            command.Parameters.AddWithValue("limit", MaximumCurveRows + 1);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetInt16(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }
        catch (PostgresException error) when (error.SqlState == UndefinedTableSqlState)
        {
            return MonsterCurveSet.Empty;
        }
        if (rows.Count > MaximumCurveRows) throw new InvalidDataException($"more than {MaximumCurveRows} monster curve rows");
        return Build(rows);
    }

    /// <summary>Validated set from raw rows (points = JSON [[level, percent], ...]); throws on any bad row.</summary>
    internal static MonsterCurveSet Build(IEnumerable<(short Map, string Group, string Stat, string Points)> rows)
    {
        var curves = new Dictionary<(short, string, string), MonsterCurve>();
        var revision = new System.Text.StringBuilder();
        foreach (var (map, group, stat, json) in rows)
        {
            var points = new List<(int, decimal)>();
            using (var document = JsonDocument.Parse(json))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"curve {map}/{group}/{stat}: points must be a JSON array");
                foreach (var point in document.RootElement.EnumerateArray())
                {
                    if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2)
                        throw new InvalidDataException($"curve {map}/{group}/{stat}: each point must be [level, percent]");
                    points.Add((point[0].GetInt32(), point[1].GetDecimal()));
                }
            }
            if (!curves.TryAdd((map, group, stat), MonsterCurve.Parse(points)))
                throw new InvalidDataException($"curve {map}/{group}/{stat} appears twice");
            revision.Append(map).Append('/').Append(group).Append('/').Append(stat).Append('=').Append(json).Append(';');
        }
        var hash = curves.Count == 0 ? "empty" : Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(revision.ToString())))[..12].ToLowerInvariant();
        return new MonsterCurveSet(curves, hash);
    }

    private static string Describe() => JsonSerializer.Serialize(new
    {
        revision = _contentRevision,
        curve_revision = MonsterCurves.Current.Revision,
        reloads = Interlocked.Read(ref _reloads),
        last_error = _lastError,
        curves = MonsterCurves.Current.All
            .OrderBy(static c => c.Key.Map).ThenBy(static c => c.Key.Group, StringComparer.Ordinal).ThenBy(static c => c.Key.Stat, StringComparer.Ordinal)
            .Select(static c => new
            {
                map = c.Key.Map,
                group = c.Key.Group,
                stat = c.Key.Stat,
                points = c.Value.Points.Select(static p => new object[] { p.Level, p.Percent })
            })
    });
}
