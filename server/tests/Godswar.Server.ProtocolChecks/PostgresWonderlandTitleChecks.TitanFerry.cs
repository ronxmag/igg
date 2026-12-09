using System.Text.RegularExpressions;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Infrastructure.WorldInstances;
using Godswar.Server.State;
using Npgsql;

namespace Godswar.Server.ProtocolChecks;

// TITAN-FERRY: the Ferryman's store has the Wonderland Blackmarket's money-safety shape (one durable debit per
// operation under concurrent replay, an exact one-time refund, a ledger row per change, nothing for a stranger).
internal static partial class PostgresWonderlandTitleChecks
{
    public const string TitanFerryCheckName =
        "PostgreSQL Titan Ferry charges and refunds once with ownership and currency evidence";

    public static async Task RunTitanFerryAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("GODSWAR_TEST_POSTGRES_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new CheckSkippedException(TitanFerryCheckName + " requires PostgreSQL");
        await using var source = NpgsqlDataSource.Create(connectionString);
        await using (var guard = source.CreateCommand("SELECT current_database();"))
        {
            var database = Convert.ToString(await guard.ExecuteScalarAsync()) ?? string.Empty;
            if (!Regex.IsMatch(database, @"^godswar_b(?:03|08|09|10|11|12)_[a-z0-9_]{1,48}$",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
                throw new CheckSkippedException(TitanFerryCheckName + " requires a disposable database");
        }
        await new PostgresSchemaMigrationRunner(source).InitializeGodswarSchemaAsync();
        await using var game = new PostgresGameStore(connectionString);
        await game.EnsureSeedDataAsync();

        foreach (var (function, cost) in new[] { (121, 10_000), (122, 12_000), (123, 16_000) })
        {
            var run = await CreateAsync(source, count: 1);
            var request = TitanFerryRequest(run, function, cost);
            await SetWalletAsync(source, request, 50_000);
            var store = new PostgresTitanFerryStore(source);
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.ChargeAsync(request, default)));
            var charged = new TitanFerryReceipt(TitanFerryStatus.Committed, 50_000 - cost, 1);
            Check.True(results.All(result => result == charged), "concurrent same-operation requests return one frozen debit receipt");
            await AssertTitanFerryWalletAsync(source, request, 50_000 - cost, 1,
                $"1:silver:-{cost}:50000:{50_000 - cost}:titan_ferry_charge");
            var committed = await TitanFerryStateAsync(source, request);
            Check.Equal(charged, await new PostgresTitanFerryStore(source).ChargeAsync(request, default),
                "a restarted store returns the original charge without a second debit");
            Check.Equal(committed, await TitanFerryStateAsync(source, request), "charge replay changes nothing");
            foreach (var conflict in new[] { request with { Cost = cost + 500 }, request with { TargetIsle = 7 },
                request with { Function = function == 121 ? 122 : 121 }, request with { Instance = WorldInstanceId.New() } })
            {
                var rejected = false;
                try { await new PostgresTitanFerryStore(source).ChargeAsync(conflict, default); }
                catch (InvalidDataException) { rejected = true; }
                Check.True(rejected, "the same operation cannot replace its frozen price, instance or destination");
                Check.Equal(committed, await TitanFerryStateAsync(source, request), "a conflicting operation alters no evidence");
            }

            var refunds = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.RefundAsync(request, default)));
            var refunded = new TitanFerryReceipt(TitanFerryStatus.Committed, 50_000, 2);
            Check.True(refunds.All(result => result == refunded), "concurrent compensation refunds the exact debit once");
            await AssertTitanFerryWalletAsync(source, request, 50_000, 2,
                $"1:silver:-{cost}:50000:{50_000 - cost}:titan_ferry_charge,2:silver:{cost}:{50_000 - cost}:50000:titan_ferry_refund");
            var compensated = await TitanFerryStateAsync(source, request);
            Check.Equal(refunded, await new PostgresTitanFerryStore(source).RefundAsync(request, default), "a refund replay does not pay twice");
            Check.True((await new PostgresTitanFerryStore(source).ChargeAsync(request, default)).Status == TitanFerryStatus.NotEligible,
                "a refunded operation is terminal: its old charge receipt cannot authorise a free crossing");
            Check.Equal(compensated, await TitanFerryStateAsync(source, request), "post-refund calls leave wallet and ledger exact");
        }

        // Refusals: too poor, never-charged refund, malformed requests, a stranger's ownership: no wallet or evidence change.
        var poorRun = await CreateAsync(source, count: 1);
        var poor = TitanFerryRequest(poorRun, 122, 12_000);
        await SetWalletAsync(source, poor, 11_999);
        var poorStore = new PostgresTitanFerryStore(source);
        var before = await TitanFerryStateAsync(source, poor);
        Check.True((await poorStore.ChargeAsync(poor, default)).Status == TitanFerryStatus.InsufficientSilver, "one silver short is refused");
        Check.True((await poorStore.RefundAsync(poor, default)).Status == TitanFerryStatus.NotEligible, "a never-charged operation cannot mint a refund");
        foreach (var invalid in new[] { poor with { TargetIsle = 1 }, poor with { TargetIsle = 10 }, poor with { Function = 59 },
            poor with { Cost = 0 }, poor with { OperationId = Guid.Empty }, poor with { Realm = RealmId.Dwargon } })
            Check.True((await poorStore.ChargeAsync(invalid, default)).Status == TitanFerryStatus.NotEligible, "a malformed or foreign request cannot debit");
        var stranger = poor with { Ownership = new(Guid.NewGuid(), poor.Ownership.Generation) };
        await SetWalletAsync(source, poor, 50_000);
        before = await TitanFerryStateAsync(source, poor);
        Check.True((await poorStore.ChargeAsync(stranger, default)).Status == TitanFerryStatus.OwnershipLost, "a stale ownership fence cannot debit");
        Check.Equal(before, await TitanFerryStateAsync(source, poor), "refused calls leave the wallet and all evidence untouched");
    }

    private static TitanFerryRequest TitanFerryRequest(WonderlandTitleRequest run, int function, int cost)
    {
        var member = run.FrozenMembers[0];
        return new(Guid.NewGuid(), new(member.AccountId, member.CharacterId), member.Ownership, run.RealmId,
            run.WorldInstanceId, 5, function, cost);
    }

    private static async Task SetWalletAsync(NpgsqlDataSource source, TitanFerryRequest request, int silver)
    {
        await using var command = source.CreateCommand("UPDATE character_base SET \"Money\"=@silver WHERE id=@character;");
        command.Parameters.AddWithValue("silver", silver);
        command.Parameters.AddWithValue("character", request.Subject.CharacterId);
        Check.Equal(1, await command.ExecuteNonQueryAsync(), "set the fixture wallet");
    }

    private static async Task<string> TitanFerryStateAsync(NpgsqlDataSource source, TitanFerryRequest request)
    {
        await using var command = source.CreateCommand("""
            SELECT jsonb_build_object('character',to_jsonb(c),
                'ledger',(SELECT jsonb_agg(to_jsonb(l) ORDER BY id) FROM character_currency_ledger l WHERE character_id=c.id),
                'inbox',(SELECT jsonb_agg(to_jsonb(i) ORDER BY id) FROM command_inbox i WHERE aggregate_key='character:'||c.id::text),
                'audit',(SELECT jsonb_agg(to_jsonb(a) ORDER BY id) FROM command_audit a WHERE aggregate_key='character:'||c.id::text))::text
            FROM character_base c WHERE id=@character;
            """);
        command.Parameters.AddWithValue("character", request.Subject.CharacterId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task AssertTitanFerryWalletAsync(NpgsqlDataSource source, TitanFerryRequest request, int silver,
        long revision, string ledger)
    {
        await using var command = source.CreateCommand("""
            SELECT c."Money",c.wallet_revision,
                (SELECT string_agg(l.wallet_revision::text||':'||l.currency_code||':'||l.delta::text||':'||
                    l.balance_before::text||':'||l.balance_after::text||':'||l.reason_code,',' ORDER BY l.wallet_revision)
                 FROM character_currency_ledger l WHERE l.character_id=c.id)
            FROM character_base c WHERE c.id=@character;
            """);
        command.Parameters.AddWithValue("character", request.Subject.CharacterId);
        await using var reader = await command.ExecuteReaderAsync();
        Check.True(await reader.ReadAsync(), "the traveller remains persisted");
        Check.Equal(silver, reader.GetInt32(0), "exact Titan Ferry Silver balance");
        Check.Equal(revision, reader.GetInt64(1), "one wallet revision per committed charge or refund");
        Check.Equal(ledger, reader.GetString(2), "one ledger row per committed change");
    }
}
