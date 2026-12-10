using System.Globalization;
using System.Text;
using Godswar.Server.Game;
using Npgsql;

namespace Godswar.Server.Infrastructure.Rates;

// SAFE-ZONES-DB (the admin 8 Dec 2026, request L): polls public.pvp_safe_areas and public.pvp_arrival_safe_points every 15 s
// (the editor's Map hub writes them). Created and seeded by migration 20261208_266_pvp_safe_zones with exactly the
// compiled values. A table that is missing or empty keeps the compiled values; a failed read keeps the last good
// snapshot. Never fails start-up.
internal static class PvpSafeZoneRuntime
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private static NpgsqlDataSource? _dataSource;
    private static string _loaded = string.Empty;

    public static async Task InitializeAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        try
        {
            _dataSource ??= NpgsqlDataSource.Create(connectionString);
            await ReloadAsync(cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.WriteLine($"[safe-zones] start-up load failed; using the compiled safe zones: {error.GetType().Name}: {error.Message}");
        }
    }

    public static async Task RunAsync(CancellationToken cancellationToken)
    {
        if (_dataSource is null)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, cancellationToken);
                await ReloadAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                Console.WriteLine($"[safe-zones] reload failed; keeping the last safe zones: {error.GetType().Name}: {error.Message}");
            }
        }
    }

    private static async Task ReloadAsync(CancellationToken cancellationToken)
    {
        var dataSource = _dataSource ?? throw new InvalidOperationException("The safe zone runtime is not initialised.");
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var fingerprint = new StringBuilder();

        List<(short, short, PvpSafeRect, bool)>? rects = null;
        if (await ExistsAsync(connection, "public.pvp_safe_areas", cancellationToken))
        {
            var rows = new List<(short, short, PvpSafeRect, bool)>();
            await using var command = new NpgsqlCommand(
                "SELECT map_id, area_index, x1, z1, x2, z2, attribute, enabled FROM public.pvp_safe_areas ORDER BY map_id, area_index",
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var rect = new PvpSafeRect(
                    reader.GetFloat(2), reader.GetFloat(3), reader.GetFloat(4), reader.GetFloat(5),
                    reader.IsDBNull(6) ? null : reader.GetInt16(6));
                var row = (reader.GetInt16(0), reader.GetInt16(1), rect, reader.GetBoolean(7));
                rows.Add(row);
                fingerprint.Append(row.ToString()).Append('\n');
            }

            rects = rows.Count > 0 ? rows : null;
        }
        else
        {
            fingerprint.Append("no rect table\n");
        }

        List<(short, short, PvpArrivalPoint, bool)>? points = null;
        if (await ExistsAsync(connection, "public.pvp_arrival_safe_points", cancellationToken))
        {
            var rows = new List<(short, short, PvpArrivalPoint, bool)>();
            await using var command = new NpgsqlCommand(
                "SELECT map_id, point_index, pos_x, pos_z, radius, enabled FROM public.pvp_arrival_safe_points ORDER BY map_id, point_index",
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var point = new PvpArrivalPoint(
                    reader.GetFloat(2), reader.GetFloat(3),
                    reader.IsDBNull(4) ? null : (decimal)reader.GetFloat(4));
                var row = (reader.GetInt16(0), reader.GetInt16(1), point, reader.GetBoolean(5));
                rows.Add(row);
                fingerprint.Append(row.ToString()).Append('\n');
            }

            points = rows.Count > 0 ? rows : null;
        }
        else
        {
            fingerprint.Append("no point table\n");
        }

        var loaded = fingerprint.ToString();
        if (loaded == _loaded)
        {
            return;
        }

        _loaded = loaded;
        var snapshot = PvpSafeZoneSnapshot.From(rects, points);
        PvpSafeZones.Install(snapshot);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[safe-zones] {snapshot.RectCount} safe rectangles ({snapshot.RectSource}), {snapshot.PointCount} arrival circles ({snapshot.PointSource})" +
            $"; maps {string.Join(',', snapshot.Rects.Keys.Order())} / {string.Join(',', snapshot.Points.Keys.Order())}"));
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(@t) IS NOT NULL", connection);
        command.Parameters.AddWithValue("t", table);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
}
