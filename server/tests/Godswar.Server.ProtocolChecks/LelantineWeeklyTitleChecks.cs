using Godswar.Server.Application.Rates;
using Godswar.Server.Application.Titles;
using Godswar.Server.State;
using Npgsql;

namespace Godswar.Server.ProtocolChecks;

// W69 (the admin console np2c o2): Hero of Lelantine (5112) pays its title reward every ISO week it is won, behind the
// hot rate title.lelantine_pays_weekly (seeded 1). The grant row itself is unchanged; 5111 Skull Crusher stays once.
internal static class LelantineWeeklyTitleChecks
{
    public const string CheckName = "Hero of Lelantine pays its title reward every week it is won (W69)";
    public const string PostgresCheckName = "Hero of Lelantine weekly reward rows on a private rig database (W69)";
    private const string ConnectionStringVariable = "GODSWAR_LELWEEKLY_POSTGRES";

    public static Task RunAsync()
    {
        ServerRates.ResetToDefaults();
        Check.True(ServerRateCatalog.TryGet(ServerRateKeys.LelantinePaysWeekly, out var definition) &&
                   definition.DefaultValue == 1m && definition.MinimumValue == 0m && definition.MaximumValue == 1m,
            "title.lelantine_pays_weekly is a 0/1 rate seeded 1");
        Check.True(TitleRewardPolicy.LelantinePaysWeekly(), "weekly pay is on with default rates");
        using (WithWeekly(0m))
        {
            Check.True(!TitleRewardPolicy.LelantinePaysWeekly(), "rate 0 turns weekly pay off");
        }

        var weekly = PostgresGameStore.FarmTitleGrantSql(weeklyWin: true);
        var old = PostgresGameStore.FarmTitleGrantSql(weeklyWin: false);
        const string grant = "ON CONFLICT (character_id, title_id) DO NOTHING";
        Check.True(weekly.Contains(grant) && old.Contains(grant), "with title.shared_expiry off the grant stays add-once (never renewed; TITLE-EXPIRY renews it when on)");
        Check.True(weekly.Contains("won AS (") && weekly.Contains("FROM won") && !weekly.Contains("FROM granted\n"),
            "weekly win: the reward row follows the win, not the grant");
        Check.True(!old.Contains("won AS") && old.Contains("FROM granted"), "off / Skull Crusher: the W65 SQL (rows the grant added)");
        Check.True(weekly.Contains("IYYY-IW") && weekly.Contains("ON CONFLICT (character_id, title_id, award_key) DO NOTHING"),
            "one row per ISO week, never overwritten");
        Check.True(TitleRewardPolicy.Find(5112) is { Weekly: true } && TitleRewardPolicy.Find(5111) is { Weekly: false },
            "5112 weekly, 5111 once");
        ServerRates.ResetToDefaults();
        return Task.CompletedTask;
    }

    private static IDisposable WithWeekly(decimal value)
    {
        var previous = ServerRates.Current;
        var values = previous.Values.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        values[ServerRateKeys.LelantinePaysWeekly] = value;
        ServerRates.Install(ServerRatesSnapshot.Create(values, previous.Revision + 1, DateTimeOffset.UtcNow,
            "lelantine-weekly-check", "test"));
        return new Restore(previous);
    }

    private sealed class Restore(ServerRatesSnapshot previous) : IDisposable
    {
        public void Dispose() => ServerRates.Install(previous);
    }

    // ---- Postgres (PRIVATE rig database godswar_lelweekly* only) -------------------------------------------------

    public static async Task RunPostgresAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new CheckSkippedException($"{PostgresCheckName} ({ConnectionStringVariable} is not set)");
        }

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var database = Convert.ToString(await dataSource.CreateCommand("SELECT current_database();").ExecuteScalarAsync()) ?? "";
        if (!database.StartsWith("godswar_lelweekly", StringComparison.Ordinal))
        {
            throw new CheckSkippedException($"{PostgresCheckName} needs the private godswar_lelweekly rig database; got '{database}'");
        }

        var character = Convert.ToInt32(await dataSource.CreateCommand(
            "SELECT id FROM public.character_base WHERE lifecycle_state = 'active' ORDER BY id LIMIT 1;").ExecuteScalarAsync());
        await using var store = new PostgresGameStore(connectionString);
        var rounds = new[] { 1, 2, 3, 4 }.Select(day => new DateTimeOffset(2001, 1, day, 0, 0, 0, TimeSpan.Zero)).ToArray();

        async Task Exec(string sql)
        {
            await using var command = dataSource.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<string[]> Keys(int title)
        {
            var keys = new List<string>();
            await using var command = dataSource.CreateCommand(
                $"SELECT award_key FROM public.character_title_reward_claims WHERE character_id = {character} AND title_id = {title} ORDER BY award_key;");
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) keys.Add(reader.GetString(0));
            return keys.ToArray();
        }

        async Task Settle(DateTimeOffset round)
        {
            await Exec("DELETE FROM public.lelantine_farm_donations; DELETE FROM public.lelantine_farm_kill_points;");
            await Exec($"INSERT INTO public.lelantine_farm_rounds (round_start, round_end) VALUES ('{round:O}', '{round.AddMinutes(45):O}');");
            await store.CreditFarmKillAsync(character, 0, 100);
            var tick = await store.AdvanceFarmRoundsAsync(DateTimeOffset.UtcNow);
            Check.True(tick.Settled >= 1, $"round {round:u} settled");
        }

        async Task Cleanup()
        {
            var list = string.Join(",", rounds.Select(r => $"'{r:O}'"));
            await Exec(
                $"DELETE FROM public.character_title_reward_claims WHERE character_id = {character} AND title_id IN (5111, 5112);" +
                $"DELETE FROM public.character_title_grants WHERE character_id = {character} AND title_id IN (5111, 5112);" +
                $"DELETE FROM public.lelantine_farm_round_rewards WHERE round_start IN ({list});" +
                $"DELETE FROM public.lelantine_farm_kill_points_archive WHERE archived_round IN ({list});" +
                $"DELETE FROM public.lelantine_farm_donations_archive WHERE archived_round IN ({list});" +
                $"DELETE FROM public.lelantine_farm_rounds WHERE round_start IN ({list});");
        }

        var previous = ServerRates.Current;
        try
        {
            ServerRates.ResetToDefaults();
            await Cleanup();
            var thisWeek = TitleRewardPolicy.AwardKey(5112, DateTimeOffset.UtcNow);

            await Settle(rounds[0]);
            Check.True((await Keys(5112)).SequenceEqual([thisWeek]), "first win: one claim row for this week");
            // Simulate the first win in an earlier week: the next win is this week's.
            await Exec($"UPDATE public.character_title_reward_claims SET award_key = 'w2000-01' WHERE character_id = {character} AND title_id = 5112;");
            await Settle(rounds[1]);
            Check.True((await Keys(5112)).SequenceEqual(["w2000-01", thisWeek]), "second week, 5112 already held: a second claim row");
            await Settle(rounds[2]);
            Check.True((await Keys(5112)).Length == 2, "a second win in the same week adds nothing");
            Check.Equal(1L, Convert.ToInt64(await dataSource.CreateCommand(
                $"SELECT count(*) FROM public.character_title_grants WHERE character_id = {character} AND title_id = 5112;").ExecuteScalarAsync()),
                "the grant row stays single");

            using (WithWeekly(0m))
            {
                await Exec($"UPDATE public.character_title_reward_claims SET award_key = 'w2000-02' WHERE character_id = {character} AND title_id = 5112 AND award_key = '{thisWeek}';");
                await Settle(rounds[3]);
                Check.True((await Keys(5112)).SequenceEqual(["w2000-01", "w2000-02"]), "switch 0: a repeat winner gets no new row (W65 behaviour)");
            }

            await store.GrantFarmTitleAsync(character, PostgresGameStore.SkullCrusherTitleId, "check");
            Check.True((await Keys(5111)).SequenceEqual(["once"]), "Skull Crusher first kill: one once row");
            await Exec($"DELETE FROM public.character_title_reward_claims WHERE character_id = {character} AND title_id = 5111;");
            await store.GrantFarmTitleAsync(character, PostgresGameStore.SkullCrusherTitleId, "check");
            Check.True((await Keys(5111)).Length == 0, "Skull Crusher already held: no new row (stays once-only)");
        }
        finally
        {
            ServerRates.Install(previous);
            await Cleanup();
        }
    }
}
