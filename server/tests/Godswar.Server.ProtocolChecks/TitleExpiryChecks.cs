using System.Buffers.Binary;
using Godswar.Server.Application.Rates;
using Godswar.Server.Application.Titles;
using Godswar.Server.Packets;
using Godswar.Server.State;
using Npgsql;

namespace Godswar.Server.ProtocolChecks;

// TITLE-EXPIRY (the admin console tt1 = o1): one end date per timed title grant, one shared sweep, a live refresh for
// online players, the time left in 10196, Hero of Lelantine 7 days (renewed by a new win), switch title.shared_expiry.
internal static class TitleExpiryChecks
{
    public const string CheckName = "Timed titles: shared expiry, time left in the title list, switch off = old rules (TITLE-EXPIRY)";
    public const string PostgresCheckName = "Timed titles: stamp, sweep, renew-on-win and Troy on a private rig database (TITLE-EXPIRY)";
    private const string ConnectionStringVariable = "GODSWAR_TITLEEXP_POSTGRES";

    public static Task RunAsync()
    {
        ServerRates.ResetToDefaults();
        Check.True(ServerRateCatalog.TryGet(TitleExpiryPolicy.SwitchKey, out var definition) &&
                   definition.DefaultValue == 1m && definition.MinimumValue == 0m && definition.MaximumValue == 1m,
            "title.shared_expiry is a 0/1 switch seeded 1");
        Check.True(TitleExpiryPolicy.IsEnabled, "shared expiry is on with default rates");

        // Minutes left, rounded up to the unit the client prints (it truncates).
        var now = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        Check.Equal(10080, TitleExpiryPolicy.MinutesLeft(now.AddDays(7), now), "fresh 7 days reads 7 Day");
        Check.Equal(10080, TitleExpiryPolicy.MinutesLeft(now.AddDays(7).AddMinutes(-5), now), "6 days 23:55 reads 7 Day");
        Check.Equal(2880, TitleExpiryPolicy.MinutesLeft(now.AddDays(1).AddMinutes(1), now), "1 day 1 minute reads 2 Day");
        Check.Equal(1440, TitleExpiryPolicy.MinutesLeft(now.AddMinutes(1439), now), "23:59 reads 1 Day");
        Check.Equal(43199, TitleExpiryPolicy.MinutesLeft(now.AddDays(29).AddMinutes(1), now), "29 days 1 minute reads 29 Day, not 1 Month");
        Check.Equal(120, TitleExpiryPolicy.MinutesLeft(now.AddMinutes(61), now), "1:01 reads 2 Hour");
        Check.Equal(59, TitleExpiryPolicy.MinutesLeft(now.AddMinutes(59), now), "under an hour reads <1 Hour");
        Check.Equal(1, TitleExpiryPolicy.MinutesLeft(now.AddSeconds(20), now), "seconds left still a timed record");
        Check.Equal(1, TitleExpiryPolicy.MinutesLeft(now.AddMinutes(-3), now), "past the date until the sweep: 1");

        // Packet: timed record state 2 + minutes at +8; permanent records byte for byte as before.
        var expiries = new Dictionary<uint, DateTimeOffset> { [5112] = now.AddDays(7) };
        var timed = PacketBuilder.MedusaDesignationInfo(5112, [5112, 5150], expiries, now);
        var plain = PacketBuilder.MedusaDesignationInfo(5112, [5112, 5150]);
        Check.Equal(36, timed.Length, "timed list has the stock length");
        Check.True(timed[12 + 5] == 2 && BinaryPrimitives.ReadInt32LittleEndian(timed.AsSpan(12 + 8)) == 10080,
            "5112 is state 2 with 10080 minutes left");
        Check.True(timed[24 + 5] == 1 && BinaryPrimitives.ReadInt32LittleEndian(timed.AsSpan(24 + 8)) == 0,
            "a permanent title stays state 1, duration 0");
        Check.True(plain[12 + 5] == 1 && plain.AsSpan(24).SequenceEqual(timed.AsSpan(24)),
            "no expiry map: every title permanent, as before");

        var character = new GameCharacter { OwnedTitleIds = [5112, 5150], SelectedTitleId = 5112, TitleExpiresAt = expiries };
        Check.True(PacketBuilder.MedusaDesignationInfo(character)[12 + 5] == 2, "the character overload sends the time left");
        using (With(TitleExpiryPolicy.SwitchKey, 0m))
        {
            Check.True(!TitleExpiryPolicy.IsEnabled && TitleExpiryPolicy.VisibleExpiries(character) is null,
                "switch 0: no time left is shown");
            Check.True(PacketBuilder.MedusaDesignationInfo(character).AsSpan()
                    .SequenceEqual(PacketBuilder.MedusaDesignationInfo(5112, [5112, 5150])),
                "switch 0: the list is byte for byte the old one");
        }

        // Hero of Lelantine grant: timed renews, untimed stays add-once.
        var oldSql = PostgresGameStore.FarmTitleGrantSql(weeklyWin: false);
        var oldWeekly = PostgresGameStore.FarmTitleGrantSql(weeklyWin: true);
        var timedSql = PostgresGameStore.FarmTitleGrantSql(weeklyWin: false, timed: true);
        var timedWeekly = PostgresGameStore.FarmTitleGrantSql(weeklyWin: true, timed: true);
        Check.True(oldSql.Contains("DO NOTHING") && oldWeekly.Contains("DO NOTHING") && !oldSql.Contains("expires_at"),
            "switch off / Skull Crusher: the grant is add-once with no end date");
        Check.True(timedSql.Contains("DO UPDATE") && timedSql.Contains("expires_at = EXCLUDED.expires_at") &&
                   timedSql.Contains("granted_by = 'lelantine-farm'") && timedWeekly.Contains("DO UPDATE"),
            "5112 with the switch on: a new win by a farm holder restarts the date; editor grants untouched");
        Check.True(timedSql.Contains("g.fresh") && timedSql.Contains("FROM inserted") &&
                   timedSql.Contains("NOT EXISTS (SELECT 1 FROM public.character_title_reward_claims"),
            "weekly pay off: neither a renewal nor a re-win after a lapse pays (first win only, W65 rule)");
        Check.True(timedWeekly.Contains("FROM won"), "weekly pay on: the reward row still follows the win (W69)");

        Check.True(TitleExpiryPolicy.BackfillSql.Contains("expires_at IS NULL") &&
                   TitleExpiryPolicy.BackfillSql.Contains("'lelantine-farm'") &&
                   TitleExpiryPolicy.BackfillSql.Contains("@battlefield_days > 0"),
            "the stamp only touches undated grants of timed sources (battlefield days 0 = permanent)");
        ServerRates.ResetToDefaults();
        return Task.CompletedTask;
    }

    private static IDisposable With(string key, decimal value)
    {
        var previous = ServerRates.Current;
        var values = previous.Values.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        values[key] = value;
        ServerRates.Install(ServerRatesSnapshot.Create(values, previous.Revision + 1, DateTimeOffset.UtcNow,
            "title-expiry-check", "test"));
        return new Restore(previous);
    }

    private sealed class Restore(ServerRatesSnapshot previous) : IDisposable
    {
        public void Dispose() => ServerRates.Install(previous);
    }

    // ---- Postgres (PRIVATE rig database godswar_titleexp* only) ---------------------------------------------------

    public static async Task RunPostgresAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new CheckSkippedException($"{PostgresCheckName} ({ConnectionStringVariable} is not set)");
        }

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var database = Convert.ToString(await dataSource.CreateCommand("SELECT current_database();").ExecuteScalarAsync()) ?? "";
        if (!database.StartsWith("godswar_titleexp", StringComparison.Ordinal))
        {
            throw new CheckSkippedException($"{PostgresCheckName} needs the private godswar_titleexp rig database; got '{database}'");
        }

        var ids = new List<int>();
        await using (var pick = dataSource.CreateCommand(
            "SELECT id FROM public.character_base WHERE lifecycle_state = 'active' ORDER BY id LIMIT 2;"))
        await using (var reader = await pick.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) ids.Add(reader.GetInt32(0));
        }

        Check.Equal(2, ids.Count, "two rig characters");
        var (a, b) = (ids[0], ids[1]);
        await using var store = new PostgresGameStore(connectionString);
        ITitleExpiryStore titles = store;
        var round = new DateTimeOffset(2001, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var rounds = string.Join(", ", Enumerable.Range(0, 5).Select(d => $"'{round.AddDays(d):O}'"));

        async Task SettleRound(int day)
        {
            var start = round.AddDays(day);
            await Exec("DELETE FROM public.lelantine_farm_donations; DELETE FROM public.lelantine_farm_kill_points;");
            await Exec($"INSERT INTO public.lelantine_farm_rounds (round_start, round_end) VALUES ('{start:O}', '{start.AddMinutes(45):O}');");
            await store.CreditFarmKillAsync(a, 0, 100);
            Check.True((await store.AdvanceFarmRoundsAsync(DateTimeOffset.UtcNow)).Settled >= 1, $"check round {day} settled");
        }

        async Task<string[]> Keys()
        {
            var keys = new List<string>();
            await using var command = dataSource.CreateCommand(
                $"SELECT award_key FROM public.character_title_reward_claims WHERE character_id = {a} AND title_id = 5112 ORDER BY award_key;");
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) keys.Add(reader.GetString(0));
            return keys.ToArray();
        }

        async Task Exec(string sql)
        {
            await using var command = dataSource.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<object?> Scalar(string sql)
        {
            await using var command = dataSource.CreateCommand(sql);
            return await command.ExecuteScalarAsync();
        }

        async Task<double?> DaysLeft(int character, int title) =>
            await Scalar($"SELECT extract(epoch FROM expires_at - now()) / 86400 FROM public.character_title_grants " +
                         $"WHERE character_id = {character} AND title_id = {title};") is decimal d ? (double)d :
            await Scalar($"SELECT 1 FROM public.character_title_grants WHERE character_id = {character} AND title_id = {title};") is null
                ? null : double.NaN;

        async Task Cleanup()
        {
            await Exec(
                $"DELETE FROM public.character_title_reward_claims WHERE character_id IN ({a},{b});" +
                $"DELETE FROM public.character_title_grants WHERE character_id IN ({a},{b});" +
                $"UPDATE public.character_base SET selected_title_id = 0 WHERE id IN ({a},{b});" +
                $"DELETE FROM public.lelantine_farm_round_rewards WHERE round_start IN ({rounds});" +
                $"DELETE FROM public.lelantine_farm_kill_points_archive WHERE archived_round IN ({rounds});" +
                $"DELETE FROM public.lelantine_farm_donations_archive WHERE archived_round IN ({rounds});" +
                $"DELETE FROM public.lelantine_farm_rounds WHERE round_start IN ({rounds});");
        }

        var previous = ServerRates.Current;
        try
        {
            ServerRates.ResetToDefaults();
            await Cleanup();
            await Exec($"""
                INSERT INTO public.character_title_grants (character_id, title_id, granted_by, note, granted_at) VALUES
                    ({a}, 5112, 'lelantine-farm', 'check', now() - interval '60 days'),
                    ({a}, 5005, 'battlefield-pindus', 'check', now() - interval '10 days'),
                    ({a}, 5123, 'troy', 'check', now() - interval '6 days'),
                    ({a}, 5150, 'editor:check', 'check', now() - interval '60 days'),
                    ({b}, 5112, 'editor:check', 'check', now() - interval '60 days'),
                    ({b}, 5015, 'battlefield-nimini', 'check', now() - interval '2 days');
                UPDATE public.character_base SET selected_title_id = 5005 WHERE id = {a};
                """);

            var sweep = await titles.SweepTimedTitlesAsync(DateTimeOffset.UtcNow, 7, [a, b]);
            Check.True(sweep.Expired.Contains((a, 5005u)) && !sweep.Expired.Contains((b, 5015u)),
                "a Pindus title past 7 days goes, a 2-day Ni Mini title stays");
            Check.Equal(0, Convert.ToInt32(await Scalar($"SELECT selected_title_id FROM public.character_base WHERE id = {a};")),
                "the worn expired title is cleared in the database");
            Check.True(await DaysLeft(a, 5112) is > 6.99 and < 7.01, "a 5112 holder gets 7 days from now (o1), not from the old grant");
            Check.True(await DaysLeft(a, 5123) is > 0.99 and < 1.01, "Troy: 7 days from its grant, 1 day left");
            Check.True(await DaysLeft(b, 5015) is > 4.99 and < 5.01, "Ni Mini: battlefield days from its grant");
            Check.True(await DaysLeft(a, 5150) is double p1 && double.IsNaN(p1) && await DaysLeft(b, 5112) is double p2 && double.IsNaN(p2),
                "editor grants (also of 5112) stay permanent");
            Check.True(sweep.OnlineTimed.Count(t => t.CharacterId == a) == 2 && sweep.OnlineTimed.Count(t => t.CharacterId == b) == 1,
                "the sweep returns the timed titles of online characters");

            var again = await titles.SweepTimedTitlesAsync(DateTimeOffset.UtcNow, 7, [a]);
            Check.True(again.Stamped == 0 && again.Expired.Count == 0, "stamping is idempotent");

            // Troy is removed by the sweep without anyone opening its page.
            await Exec($"UPDATE public.character_title_grants SET expires_at = now() - interval '1 second' WHERE character_id = {a} AND title_id = 5123;");
            var troy = await titles.SweepTimedTitlesAsync(DateTimeOffset.UtcNow, 7, []);
            Check.True(troy.Expired.SequenceEqual([(a, 5123u)]), "Troy 5123 is removed by the 30 s sweep");

            // A new Lelantine win by the holder restarts the 7 days; weekly pay off writes no reward row for a renewal.
            await Exec($"UPDATE public.character_title_grants SET expires_at = now() + interval '1 hour' WHERE character_id = {a} AND title_id = 5112;");
            using (With(ServerRateKeys.LelantinePaysWeekly, 0m))
            {
                await Exec("DELETE FROM public.lelantine_farm_donations; DELETE FROM public.lelantine_farm_kill_points;");
                await Exec($"INSERT INTO public.lelantine_farm_rounds (round_start, round_end) VALUES ('{round:O}', '{round.AddMinutes(45):O}');");
                await store.CreditFarmKillAsync(a, 0, 100);
                var tick = await store.AdvanceFarmRoundsAsync(DateTimeOffset.UtcNow);
                Check.True(tick.Settled >= 1, "the check round settled");
            }

            Check.True(await DaysLeft(a, 5112) is > 6.99 and < 7.01, "renew-on-win: 7 days again");
            Check.Equal(0L, Convert.ToInt64(await Scalar(
                    $"SELECT count(*) FROM public.character_title_reward_claims WHERE character_id = {a} AND title_id = 5112;")),
                "weekly pay off: the renewal writes no reward row");

            // Weekly pay off: a re-win after the title lapsed does not pay again (first win only).
            await Exec($"DELETE FROM public.character_title_grants WHERE character_id = {a} AND title_id = 5112;" +
                       $"INSERT INTO public.character_title_reward_claims (character_id, title_id, award_key, earned_by) " +
                       $"VALUES ({a}, 5112, 'w2000-01', 'lelantine-farm');");
            var round2 = round.AddDays(1);
            using (With(ServerRateKeys.LelantinePaysWeekly, 0m))
            {
                await Exec("DELETE FROM public.lelantine_farm_donations; DELETE FROM public.lelantine_farm_kill_points;");
                await Exec($"INSERT INTO public.lelantine_farm_rounds (round_start, round_end) VALUES ('{round2:O}', '{round2.AddMinutes(45):O}');");
                await store.CreditFarmKillAsync(a, 0, 100);
                Check.True((await store.AdvanceFarmRoundsAsync(DateTimeOffset.UtcNow)).Settled >= 1, "the second check round settled");
            }

            Check.True(await DaysLeft(a, 5112) is > 6.99 and < 7.01, "a re-win after the lapse grants 7 days again");
            Check.Equal(1L, Convert.ToInt64(await Scalar(
                    $"SELECT count(*) FROM public.character_title_reward_claims WHERE character_id = {a} AND title_id = 5112;")),
                "weekly pay off: a re-win after the lapse pays nothing new");

            // Live defaults (shared expiry on, weekly pay on): the winner's 5112 renews to 7 days and the weekly reward
            // row follows the win (W69), one per ISO week.
            ServerRates.ResetToDefaults();
            Check.True(TitleRewardPolicy.LelantinePaysWeekly() && TitleExpiryPolicy.IsEnabled, "live default rates");
            var thisWeek = TitleRewardPolicy.AwardKey(5112, DateTimeOffset.UtcNow);
            await Exec($"DELETE FROM public.character_title_reward_claims WHERE character_id = {a} AND title_id = 5112;" +
                       $"UPDATE public.character_title_grants SET expires_at = now() + interval '1 hour' WHERE character_id = {a} AND title_id = 5112;");
            await SettleRound(2);
            Check.True(await DaysLeft(a, 5112) is > 6.99 and < 7.01 && (await Keys()).SequenceEqual([thisWeek]),
                "weekly on: the holder's win renews 7 days and writes this week's reward row");
            await SettleRound(3);
            Check.True((await Keys()).SequenceEqual([thisWeek]), "weekly on: a second win the same week adds no row");
            await Exec($"UPDATE public.character_title_reward_claims SET award_key = 'w2000-03' WHERE character_id = {a} AND title_id = 5112;");
            await SettleRound(4);
            Check.True((await Keys()).SequenceEqual(["w2000-03", thisWeek]), "weekly on: a win in a later week adds that week's row");

            // Switch off: a 5112 grant has no date and is never renewed (old rules).
            await Exec($"DELETE FROM public.character_title_grants WHERE character_id = {a} AND title_id = 5112;");
            using (With(TitleExpiryPolicy.SwitchKey, 0m))
            {
                await store.GrantFarmTitleAsync(a, PostgresGameStore.HeroOfLelantineTitleId, "check");
            }

            Check.True(await DaysLeft(a, 5112) is double off && double.IsNaN(off), "switch 0: 5112 granted permanent");
        }
        finally
        {
            ServerRates.Install(previous);
            await Cleanup();
        }
    }
}
