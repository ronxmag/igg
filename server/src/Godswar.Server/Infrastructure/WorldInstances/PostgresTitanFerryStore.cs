using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Godswar.Server.Application.Characters;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Infrastructure.Characters;
using Godswar.Server.Infrastructure.Inventory;
using Npgsql;
using NpgsqlTypes;

namespace Godswar.Server.Infrastructure.WorldInstances;

/// <summary>
/// TITAN-FERRY: the Ferryman's durable debit and refund, the same shape as PostgresWonderlandBlackmarketStore: one
/// transaction locks the character row, writes the silver change, a command_audit + command_inbox receipt (so a
/// replay of the same operation id returns the same receipt and never debits twice) and a character_currency_ledger
/// row. A refund is only allowed against an exact committed debit. Whether the character is in a live Titans run,
/// alive and beside the Ferryman is checked by the caller (the run state is in memory, not in the database).
/// </summary>
internal sealed class PostgresTitanFerryStore(NpgsqlDataSource dataSource) : ITitanFerryStore
{
    private readonly NpgsqlDataSource _dataSource = dataSource;
    public Task<TitanFerryReceipt> ChargeAsync(TitanFerryRequest request, CancellationToken token) =>
        ChangeAsync(request, refund: false, token);
    public Task<TitanFerryReceipt> RefundAsync(TitanFerryRequest request, CancellationToken token) =>
        ChangeAsync(request, refund: true, token);

    private async Task<TitanFerryReceipt> ChangeAsync(TitanFerryRequest request, bool refund, CancellationToken token)
    {
        if (!request.IsValid) return Failure(TitanFerryStatus.NotEligible);
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var owner = await new PostgresPlayerOwnershipGuard(_dataSource).LockCurrentAsync(
            connection, transaction, request.Subject, request.Ownership, token);
        // Compensation is tied to an exact committed debit and can finish even if the original session lost
        // ownership while the relocation was being rejected.
        if (!refund && owner.Status != PlayerOwnershipValidationStatus.Current)
            return Failure(TitanFerryStatus.OwnershipLost);
        if (!refund && await ReadReceiptAsync(connection, transaction, request, refund: true, token) is not null)
            return Failure(TitanFerryStatus.NotEligible);
        var prior = await ReadReceiptAsync(connection, transaction, request, refund, token);
        if (prior is not null) return prior;
        if (refund && await ReadReceiptAsync(connection, transaction, request, refund: false, token) is null)
            return Failure(TitanFerryStatus.NotEligible);

        int balance;
        long revision;
        await using (var read = new NpgsqlCommand("""
            SELECT c."Money",c.wallet_revision FROM character_base c
            WHERE c.id=@character AND c.account_id=@account AND c.server_id=@realm
              AND c.lifecycle_state='active' FOR UPDATE OF c;
            """, connection, transaction))
        {
            AddIdentity(read, request);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return Failure(TitanFerryStatus.NotEligible);
            balance = reader.GetInt32(0);
            revision = reader.GetInt64(1);
        }
        if (!refund && balance < request.Cost) return Failure(TitanFerryStatus.InsufficientSilver);
        if (revision == long.MaxValue || refund && balance > int.MaxValue - request.Cost)
            return Failure(TitanFerryStatus.Unavailable);
        if (!await PostgresCharacterEconomyBaseline.EnsureAsync(connection, transaction,
                request.Subject.AccountId, request.Subject.CharacterId, 30, token))
            return Failure(TitanFerryStatus.OwnershipLost);
        var after = checked(balance + (refund ? request.Cost : -request.Cost));
        var receipt = new TitanFerryReceipt(TitanFerryStatus.Committed, after, revision + 1);
        await using (var update = new NpgsqlCommand("""
            UPDATE character_base SET "Money"=@after,wallet_revision=@revision
            WHERE id=@character AND account_id=@account AND server_id=@realm
              AND "Money"=@before AND wallet_revision=@previous;
            """, connection, transaction))
        {
            AddIdentity(update, request);
            update.Parameters.AddWithValue("before", balance);
            update.Parameters.AddWithValue("after", after);
            update.Parameters.AddWithValue("previous", revision);
            update.Parameters.AddWithValue("revision", receipt.WalletRevision);
            if (await update.ExecuteNonQueryAsync(token) != 1) throw new InvalidDataException("Titan ferry wallet changed while locked.");
        }
        await WriteReceiptAsync(connection, transaction, request, refund, balance, receipt, token);
        await transaction.CommitAsync(token);
        return receipt;
    }

    private static TitanFerryReceipt Failure(TitanFerryStatus status) => new(status, 0, 0);
    private static string Family(bool refund) => refund ? "titan_ferry_refund" : "titan_ferry_charge";
    private static byte[] RequestHash(TitanFerryRequest request) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request)));
    private static void AddIdentity(NpgsqlCommand command, TitanFerryRequest request)
    {
        command.Parameters.AddWithValue("account", request.Subject.AccountId);
        command.Parameters.AddWithValue("character", request.Subject.CharacterId);
        command.Parameters.AddWithValue("realm", checked((short)request.Realm.Value));
    }

    private static async Task<TitanFerryReceipt?> ReadReceiptAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, TitanFerryRequest request, bool refund, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT request_hash,result_payload::text FROM command_inbox WHERE principal_type='account'
              AND principal_key=@principal AND aggregate_type='character' AND aggregate_key=@aggregate
              AND command_family=@family AND operation_id=@operation;
            """, connection, transaction);
        AddCommandIdentity(command, request, refund);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        if (!CryptographicOperations.FixedTimeEquals(reader.GetFieldValue<byte[]>(0), RequestHash(request)))
            throw new InvalidDataException("Titan ferry operation identity was reused with different inputs.");
        return JsonSerializer.Deserialize<TitanFerryReceipt>(reader.GetString(1))
            ?? throw new InvalidDataException("Titan ferry receipt is invalid.");
    }

    private static async Task WriteReceiptAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        TitanFerryRequest request, bool refund, int before, TitanFerryReceipt receipt, CancellationToken token)
    {
        var payload = JsonSerializer.Serialize(receipt);
        await using var command = new NpgsqlCommand("""
            WITH audit AS (
              INSERT INTO command_audit(principal_type,principal_key,aggregate_type,aggregate_key,command_family,
                operation_id,request_hash,outcome_code,detail_payload)
              VALUES('account',@principal,'character',@aggregate,@family,@operation,@requestHash,'committed',@detail)
              RETURNING id), inbox AS (
              INSERT INTO command_inbox(principal_type,principal_key,aggregate_type,aggregate_key,command_family,
                operation_id,request_hash,result_contract_version,result_code,result_payload,result_hash,audit_id)
              SELECT 'account',@principal,'character',@aggregate,@family,@operation,@requestHash,1,'committed',@payload,@resultHash,id
              FROM audit RETURNING id)
            INSERT INTO character_currency_ledger(command_inbox_id,account_id,character_id,wallet_revision,
              currency_code,delta,balance_before,balance_after,reason_code)
            SELECT id,@account,@character,@revision,'silver',@delta,@before,@after,@family FROM inbox;
            """, connection, transaction);
        AddCommandIdentity(command, request, refund);
        AddIdentity(command, request);
        command.Parameters.Add("requestHash", NpgsqlDbType.Bytea).Value = RequestHash(request);
        command.Parameters.Add("resultHash", NpgsqlDbType.Bytea).Value = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        command.Parameters.Add("detail", NpgsqlDbType.Jsonb).Value = JsonSerializer.Serialize(new { request, receipt });
        command.Parameters.Add("payload", NpgsqlDbType.Jsonb).Value = payload;
        command.Parameters.AddWithValue("revision", receipt.WalletRevision);
        command.Parameters.AddWithValue("delta", receipt.Silver - before);
        command.Parameters.AddWithValue("before", before);
        command.Parameters.AddWithValue("after", receipt.Silver);
        if (await command.ExecuteNonQueryAsync(token) != 1) throw new InvalidDataException("Titan ferry ledger was not written exactly once.");
    }

    private static void AddCommandIdentity(NpgsqlCommand command, TitanFerryRequest request, bool refund)
    {
        command.Parameters.AddWithValue("principal", request.Subject.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("aggregate", $"character:{request.Subject.CharacterId}");
        command.Parameters.AddWithValue("family", Family(refund));
        command.Parameters.Add("operation", NpgsqlDbType.Bytea).Value = request.OperationId.ToByteArray();
    }
}
