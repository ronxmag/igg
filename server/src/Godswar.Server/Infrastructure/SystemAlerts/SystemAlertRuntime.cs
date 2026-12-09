using System.Text.Json;
using Godswar.Server.Application.SystemAlerts;
using Alerts = Godswar.Server.Application.SystemAlerts.SystemAlerts;
using Npgsql;

namespace Godswar.Server.Infrastructure.SystemAlerts;

/// <summary>
/// IG2: hot reload of <c>public.system_alert_settings</c> (migration 249) into <see cref="Application.SystemAlerts.SystemAlerts"/>.
/// Read at start-up, then every 10 s when a cheap fingerprint moved, or at once on the loopback management
/// <c>POST /system-alerts/reload</c> (the editor calls it after a save). One row the server cannot use (unknown id, not
/// editable here, bad value) is skipped and logged, and that alert keeps today's behaviour; the other rows load. A load that
/// fails as a whole (database unreachable) keeps the last good settings (at start-up: none, which is today's behaviour).
/// A missing table is the same as an empty one.
/// </summary>
internal static class SystemAlertRuntime
{
    private const string UndefinedTableSqlState = "42P01";
    private const int MaximumRows = 500;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static NpgsqlDataSource? _dataSource;
    private static string _fingerprint = string.Empty;
    private static string _refusedFingerprint = string.Empty;
    private static long _reloads;
    private static string _lastError = string.Empty;

    /// <summary>The management hook (<c>POST /system-alerts/reload</c>): (HTTP status, JSON).</summary>
    public static Func<CancellationToken, Task<(int Status, string Json)>>? ReloadHook { get; private set; }

    /// <summary>The management describe hook (<c>GET /admin/system-alerts</c>).</summary>
    public static Func<string>? DescribeHook { get; private set; }

    internal const string FingerprintSql = """
        SELECT concat_ws('|',
          (SELECT count(*) FROM public.system_alert_settings),
          (SELECT coalesce(max(updated_at)::text, '') FROM public.system_alert_settings),
          (SELECT coalesce(string_agg(relname || ':' || (n_tup_ins + n_tup_upd + n_tup_del + n_tup_hot_upd), ','), '')
             FROM pg_stat_user_tables WHERE schemaname = 'public' AND relname = 'system_alert_settings'))
        """;

    /// <summary>Never fails start-up: with no database or no table every alert keeps today's behaviour.</summary>
    public static async Task InitializeAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        DescribeHook = Describe;
        ReloadHook = ReloadForManagementAsync;
        try
        {
            _dataSource ??= NpgsqlDataSource.Create(connectionString);
            await ReloadAsync("start-up", force: true, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _lastError = error.Message;
            Console.WriteLine($"[system-alerts] start-up load failed; every alert as today: {error.GetType().Name}: {error.Message}");
        }
    }

    public static async Task RunAsync(CancellationToken cancellationToken)
    {
        if (_dataSource is null) return;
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
                Console.WriteLine($"[system-alerts] reload failed; keeping revision {Alerts.Current.Revision}: {error.GetType().Name}: {error.Message}");
            }
        }
    }

    private static async Task<(int Status, string Json)> ReloadForManagementAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReloadAsync("management", force: true, cancellationToken);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or FormatException)
        {
            _lastError = error.Message;
            return (422, JsonSerializer.Serialize(new
            {
                ok = false,
                error = "invalid_content",
                message = "The alert settings were not loaded: " + error.Message.TrimEnd('.') + ". The game keeps the last good settings.",
                revision = Alerts.Current.Revision
            }));
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            _lastError = error.Message;
            return (503, JsonSerializer.Serialize(new { ok = false, error = "unavailable", message = error.Message }));
        }
        return (200, JsonSerializer.Serialize(new
        {
            ok = true, revision = Alerts.Current.Revision, rows = Alerts.Current.Rows.Count, skipped = Alerts.Current.Skipped
        }));
    }

    internal static async Task ReloadAsync(string why, bool force, CancellationToken cancellationToken)
    {
        var dataSource = _dataSource ?? throw new InvalidOperationException("The system alert runtime is not initialised.");
        await Gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            var fingerprint = await FingerprintAsync(connection, cancellationToken);
            if (!force && (fingerprint == _fingerprint || fingerprint == _refusedFingerprint)) return;
            SystemAlertSnapshot snapshot;
            try
            {
                snapshot = Alerts.Build(await ReadRowsAsync(connection, cancellationToken));
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or FormatException)
            {
                _refusedFingerprint = fingerprint;
                Console.WriteLine($"[system-alerts] {why} reload refused; keeping revision {Alerts.Current.Revision}: {error.Message}");
                throw;
            }
            var previous = Alerts.Current.Revision;
            Alerts.Install(snapshot);
            _fingerprint = fingerprint;
            _refusedFingerprint = string.Empty;
            _lastError = snapshot.Skipped.Count == 0 ? string.Empty : "rows not loaded: " + string.Join("; ", snapshot.Skipped);
            Interlocked.Increment(ref _reloads);
            if (previous != snapshot.Revision || why != "poll")
            {
                Console.WriteLine($"[system-alerts] {why} reload: revision={snapshot.Revision} rows={snapshot.Rows.Count} new-hooks-on={string.Join(',', snapshot.HooksOn)}");
                foreach (var skipped in snapshot.Skipped)
                    Console.WriteLine($"[system-alerts] row skipped (that alert stays as today): {skipped}");
            }
        }
        finally
        {
            Gate.Release();
        }
    }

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

    private static async Task<List<(string, bool, string?, string?, string?, string)>> ReadRowsAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var rows = new List<(string, bool, string?, string?, string?, string)>();
        try
        {
            await using var command = new NpgsqlCommand(
                "SELECT alert_id, enabled, channels, colour, template, filters::text FROM public.system_alert_settings ORDER BY alert_id LIMIT @limit",
                connection);
            command.Parameters.AddWithValue("limit", MaximumRows + 1);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetString(0), reader.GetBoolean(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetString(5)));
        }
        catch (PostgresException error) when (error.SqlState == UndefinedTableSqlState)
        {
            return [];
        }
        if (rows.Count > MaximumRows) throw new InvalidDataException($"more than {MaximumRows} alert rows");
        return rows;
    }

    /// <summary>GET /admin/system-alerts: the catalogue, the settings now live, and which hooks are on.</summary>
    internal static string Describe()
    {
        var snapshot = Alerts.Current;
        using var catalogue = JsonDocument.Parse(Alerts.CatalogueJson);
        return JsonSerializer.Serialize(new
        {
            revision = snapshot.Revision,
            reloads = Interlocked.Read(ref _reloads),
            last_error = _lastError,
            skipped = snapshot.Skipped,
            hooks_on = snapshot.HooksOn.Order(StringComparer.Ordinal).ToArray(),
            settings = snapshot.Rows.Values.OrderBy(static r => r.Id, StringComparer.Ordinal).Select(static r => new
            {
                id = r.Id,
                enabled = r.Enabled,
                channels = r.Channels,
                colour = r.Colour,
                template = r.Template,
                per_minute = r.Id == SystemAlertIds.Limits ? r.PerMinute : (int?)null,
                repeat_seconds = r.Id == SystemAlertIds.Limits ? r.RepeatSeconds : (int?)null
            }),
            catalogue = catalogue.RootElement
        });
    }
}
