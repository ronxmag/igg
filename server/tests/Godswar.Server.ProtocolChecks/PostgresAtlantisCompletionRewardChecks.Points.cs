using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Infrastructure.WorldInstances;
using Npgsql;

namespace Godswar.Server.ProtocolChecks;

internal static partial class PostgresAtlantisCompletionRewardChecks
{
    /// <summary>
    /// ATLANTIS-POINTS (W64): with atlantis.pays_points = 1 a settlement pays exchange_point at x1 (the Honor
    /// multiplier is ignored), leaves Honor and wallet_revision alone, records currency 'exchange_point' on the
    /// header and every member row, and replays as Duplicate.
    /// </summary>
    private static async Task CheckPointsAwardAsync(NpgsqlDataSource source)
    {
        CompletionFixture fixture;
        using (InstanceCallerHandlerChecks.WithAtlantisRates(paysPoints: 1m, honorMultiplier: 3m))
        {
            fixture = await CreateFixtureAsync(source, 2);
        }
        Check.True(fixture.Request.Award is { Currency: AtlantisRewardCurrency.Point, HardPoints: 2800 },
            "with the switch on a full clear pays 2,800 Points (x1, the x3 Honor multiplier is not used)");
        var before = await ReadPointStateAsync(source, fixture);
        var honorBefore = await ReadCharactersAsync(source, fixture);
        var applied = await new PostgresAtlantisCompletionRewardStore(source).SettleAsync(fixture.Request);
        Check.True(applied.Status == AtlantisCompletionRewardStatus.Applied && applied.Members.Count == 2 &&
            applied.Members.All(member => member.Currency == AtlantisRewardCurrency.Point),
            "a Points settlement applies and its receipt names the Point balance");
        var after = await ReadPointStateAsync(source, fixture);
        var honorAfter = await ReadCharactersAsync(source, fixture);
        for (var index = 0; index < before.Length; index++)
        {
            var receipt = applied.Members.Single(member => member.CharacterId == before[index].CharacterId);
            Check.True(after[index].Point == before[index].Point + 2800 &&
                receipt.BalanceBefore == before[index].Point && receipt.BalanceAfter == after[index].Point &&
                after[index].WalletRevision == before[index].WalletRevision &&
                honorAfter[index].Honor == honorBefore[index].Honor &&
                honorAfter[index].Revision == honorBefore[index].Revision + 1,
                "exchange_point rises by 2,800, Honor and wallet_revision stay, medusa_reward_revision moves once");
        }
        await using (var currency = source.CreateCommand(
            """
            SELECT (SELECT currency FROM public.atlantis_completion_rewards WHERE admission_reservation_id=@reservation),
                   (SELECT array_agg(DISTINCT currency) FROM public.atlantis_completion_reward_members
                    WHERE character_id=ANY(@ids));
            """))
        {
            currency.Parameters.AddWithValue("reservation", fixture.Request.AdmissionReservationId);
            currency.Parameters.AddWithValue("ids", fixture.Request.AdmittedCharacterIds.ToArray());
            await using var reader = await currency.ExecuteReaderAsync();
            Check.True(await reader.ReadAsync() && reader.GetString(0) == "exchange_point" &&
                reader.GetFieldValue<string[]>(1).SequenceEqual(["exchange_point"]),
                "the header and member rows record currency exchange_point");
        }
        var replay = await new PostgresAtlantisCompletionRewardStore(source).SettleAsync(fixture.Request);
        Check.True(replay.Status == AtlantisCompletionRewardStatus.Duplicate &&
            replay.Members.SequenceEqual(applied.Members) &&
            (await ReadPointStateAsync(source, fixture)).SequenceEqual(after),
            "a Points settlement replays as Duplicate with the same receipt and no second payment");

        // The same run read as Honor (switch flipped back between attempts) is a different request.
        var asHonor = CopyRequest(fixture.Request);
        Check.True(asHonor.Award.Currency == AtlantisRewardCurrency.Honor &&
            asHonor.RequestHash != fixture.Request.RequestHash,
            "an Honor request for the same run has its own hash");
        var conflict = await new PostgresAtlantisCompletionRewardStore(source).SettleAsync(asHonor);
        Check.True(conflict.Status == AtlantisCompletionRewardStatus.RequestConflict &&
            (await ReadPointStateAsync(source, fixture)).SequenceEqual(after) &&
            (await ReadCharactersAsync(source, fixture)).SequenceEqual(honorAfter),
            "a settled Points run cannot be paid again as Honor");

        // Honor runs (switch 0) record currency honor.
        var honorFixture = await CreateFixtureAsync(source, 1);
        var honorApplied = await new PostgresAtlantisCompletionRewardStore(source).SettleAsync(honorFixture.Request);
        await using var honorCurrency = source.CreateCommand(
            "SELECT currency FROM public.atlantis_completion_rewards WHERE admission_reservation_id=@reservation;");
        honorCurrency.Parameters.AddWithValue("reservation", honorFixture.Request.AdmissionReservationId);
        Check.True(honorApplied.Status == AtlantisCompletionRewardStatus.Applied &&
            honorApplied.Members.Single().Currency == AtlantisRewardCurrency.Honor &&
            Convert.ToString(await honorCurrency.ExecuteScalarAsync()) == "honor",
            "with the switch off the run pays Honor and records currency honor");
    }

    /// <summary>
    /// ATLANTIS-TIMEOUT (W64): a run that reaches its forty-minute deadline ends exactly at 40:00 and must settle,
    /// paying its score tier in either currency. Before migration 260 the database refused it (duration under 40:00).
    /// </summary>
    private static async Task CheckTimedOutRunSettlesAsync(NpgsqlDataSource source)
    {
        foreach (var paysPoints in new[] { true, false })
        {
            CompletionFixture fixture;
            using (InstanceCallerHandlerChecks.WithAtlantisRates(paysPoints ? 1m : 0m, honorMultiplier: 3m))
            {
                fixture = await CreateFixtureAsync(source, 1, duration: TimeSpan.FromMinutes(40), finalScore: 63);
            }
            var label = paysPoints ? "switch 1" : "switch 0";
            Check.True(fixture.Request.Elapsed == TimeSpan.FromMinutes(40) &&
                fixture.Request.Award is { TitleId: 0 } award &&
                award.HardPoints == (paysPoints ? 600 : 1_800) &&
                award.Currency == (paysPoints ? AtlantisRewardCurrency.Point : AtlantisRewardCurrency.Honor),
                $"{label}: a run timed out at exactly 40:00 with 63 points earns the 50 tier");
            var points = await ReadPointStateAsync(source, fixture);
            var honor = await ReadCharactersAsync(source, fixture);
            var applied = await new PostgresAtlantisCompletionRewardStore(source).SettleAsync(fixture.Request);
            var pointsAfter = await ReadPointStateAsync(source, fixture);
            var honorAfter = await ReadCharactersAsync(source, fixture);
            Check.True(applied.Status == AtlantisCompletionRewardStatus.Applied &&
                (paysPoints
                    ? pointsAfter[0].Point == points[0].Point + 600 && honorAfter[0].Honor == honor[0].Honor
                    : honorAfter[0].Honor == honor[0].Honor + 1_800 && pointsAfter[0].Point == points[0].Point),
                $"{label}: the database accepts the 40:00 settlement and pays it");
        }
        Check.Throws<ArgumentException>(() => new AtlantisCompletionRewardRequest(
                Godswar.Server.Domain.World.Instances.WorldInstanceId.New(),
                Godswar.Server.Domain.World.Instances.RealmId.Tempest, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(-50), DateTimeOffset.UtcNow.AddMinutes(-50).AddMinutes(40).AddTicks(1),
                0, [new(1, 1)], [new(1, 1)]),
            "a run that outlived 40:00 is still invalid evidence");
    }

    /// <summary>
    /// ATLANTIS-TIMEOUT (W64): a 40:00 run refused by the old strict check leaves nothing behind, and once the check is
    /// relaxed (migration 260) the same request pays exactly once: every later attempt, a concurrent burst and a
    /// restarted store all get Duplicate from the per-run keys (world_instance_id, admission_reservation_id) and the
    /// per-character member key, with the balance unchanged.
    /// </summary>
    private static async Task CheckStuckTimedOutRunPaysOnceAsync(NpgsqlDataSource source)
    {
        await SetStrictDurationAsync(source, strict: true);
        try
        {
            CompletionFixture fixture;
            using (InstanceCallerHandlerChecks.WithAtlantisRates(paysPoints: 1m, honorMultiplier: 3m))
            {
                fixture = await CreateFixtureAsync(source, 1, duration: TimeSpan.FromMinutes(40), finalScore: 0);
            }
            var before = await ReadPointStateAsync(source, fixture);
            var refused = 0;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try { await new PostgresAtlantisCompletionRewardStore(source).SettleAsync(fixture.Request); }
                catch (PostgresException error) when (error.SqlState == "23514") { refused++; }
            }
            Check.True(refused == 3 && (await ReadPointStateAsync(source, fixture)).SequenceEqual(before) &&
                await ReadRewardCountsAsync(source, fixture) == new RewardRowCounts(0, 0, 0),
                "before the fix a 40:00 run is refused every time (23514) and leaves no row and no payment");

            await SetStrictDurationAsync(source, strict: false);
            var applied = await new PostgresAtlantisCompletionRewardStore(source).SettleAsync(fixture.Request);
            var paid = await ReadPointStateAsync(source, fixture);
            Check.True(applied.Status == AtlantisCompletionRewardStatus.Applied && paid[0].Point == before[0].Point + 200,
                "the same stuck request pays once (200 Points) after the check is relaxed");
            var again = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                new PostgresAtlantisCompletionRewardStore(source).SettleAsync(fixture.Request)));
            Check.True(again.All(result => result.Status == AtlantisCompletionRewardStatus.Duplicate &&
                    result.Members.SequenceEqual(applied.Members)) &&
                (await ReadPointStateAsync(source, fixture)).SequenceEqual(paid) &&
                await ReadRewardCountsAsync(source, fixture) == new RewardRowCounts(1, 1, 0),
                "later and concurrent retries of that run are Duplicate: one header, one member row, no second payment");
        }
        finally
        {
            await SetStrictDurationAsync(source, strict: false);
        }
    }

    private static async Task SetStrictDurationAsync(NpgsqlDataSource source, bool strict)
    {
        await using var command = source.CreateCommand($"""
            ALTER TABLE public.atlantis_completion_rewards DROP CONSTRAINT IF EXISTS ck_atlantis_completion_rewards_duration;
            ALTER TABLE public.atlantis_completion_rewards ADD CONSTRAINT ck_atlantis_completion_rewards_duration
                CHECK (completed_at_ticks - started_at_ticks {(strict ? "<" : "<=")} 24000000000){(strict ? " NOT VALID" : "")};
            """);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<PointState[]> ReadPointStateAsync(NpgsqlDataSource source, CompletionFixture fixture)
    {
        await using var command = source.CreateCommand(
            "SELECT id, exchange_point, wallet_revision FROM public.character_base WHERE id=ANY(@ids) ORDER BY id;");
        command.Parameters.AddWithValue("ids", fixture.Request.AdmittedCharacterIds.ToArray());
        var rows = new List<PointState>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2)));
        return rows.ToArray();
    }

    private readonly record struct PointState(int CharacterId, int Point, long WalletRevision);
}
