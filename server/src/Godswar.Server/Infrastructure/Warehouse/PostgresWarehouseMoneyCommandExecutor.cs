using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Godswar.Server.Application.Characters;
using Godswar.Server.Application.Commands;
using Godswar.Server.Application.Warehouse;
using Godswar.Server.Infrastructure.Characters;
using Godswar.Server.Infrastructure.Inventory;
using Npgsql;
using NpgsqlTypes;

namespace Godswar.Server.Infrastructure.Warehouse;

internal sealed class PostgresWarehouseMoneyCommandExecutor : IWarehouseMoneyCommandExecutor
{
    private const string Family = "warehouse_money";
    private const int MaximumSilver = int.MaxValue;
    private readonly NpgsqlDataSource _dataSource;
    private readonly PostgresPlayerOwnershipGuard _ownershipGuard;

    public PostgresWarehouseMoneyCommandExecutor(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _ownershipGuard = new PostgresPlayerOwnershipGuard(dataSource);
    }

    public async Task<WarehouseMoneyResult> ExecuteAsync(
        CommandSubject subject,
        PlayerOwnershipFence ownership,
        int realmId,
        Guid operationId,
        WarehouseMoneyOperation operation,
        int amount,
        CancellationToken cancellationToken = default)
    {
        if (subject.AccountId <= 0 || subject.CharacterId <= 0 || realmId <= 0 ||
            operationId == Guid.Empty || !Enum.IsDefined(operation))
        {
            throw new ArgumentException("The warehouse money identity is invalid.");
        }
        if (amount <= 0)
        {
            return new(WarehouseMoneyStatus.InvalidAmount, 0, 0, 0);
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var validation = await _ownershipGuard.LockCurrentAsync(
            connection, transaction, subject, ownership, cancellationToken);
        if (validation.Status == PlayerOwnershipValidationStatus.CharacterNotFound)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new(WarehouseMoneyStatus.Conflict, 0, 0, 0);
        }
        validation.RequireCurrent();

        var state = await LockCharacterAsync(connection, transaction, subject, realmId, cancellationToken);
        if (state is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new(WarehouseMoneyStatus.Conflict, 0, 0, 0);
        }

        var canonical = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            v = 1, subject.AccountId, subject.CharacterId, realmId, operation, amount
        }));
        var requestHash = SHA256.HashData(canonical);
        var operationBytes = operationId.ToByteArray();
        var principal = subject.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var aggregate = $"character:{subject.CharacterId}";
        var existing = await ReadInboxAsync(connection, transaction, principal, aggregate, operationBytes, cancellationToken);
        if (existing is not null)
        {
            if (!CryptographicOperations.FixedTimeEquals(existing.Value.RequestHash, requestHash))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new(WarehouseMoneyStatus.Conflict, state.WalletSilver, state.StoredSilver, state.WalletRevision);
            }
            await transaction.CommitAsync(cancellationToken);
            return new(existing.Value.Status, existing.Value.WalletSilver, existing.Value.StoredSilver, existing.Value.WalletRevision);
        }

        if (!await PostgresCharacterEconomyBaseline.EnsureAsync(
                connection, transaction, subject.AccountId, subject.CharacterId,
                commandTimeoutSeconds: 30, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new(WarehouseMoneyStatus.Conflict, state.WalletSilver, state.StoredSilver, state.WalletRevision);
        }

        var status = operation switch
        {
            WarehouseMoneyOperation.Deposit when state.WalletSilver < amount => WarehouseMoneyStatus.InsufficientFunds,
            WarehouseMoneyOperation.Deposit when (long)state.StoredSilver + amount > MaximumSilver => WarehouseMoneyStatus.BalanceLimit,
            WarehouseMoneyOperation.Withdraw when state.StoredSilver < amount => WarehouseMoneyStatus.InsufficientStorage,
            WarehouseMoneyOperation.Withdraw when (long)state.WalletSilver + amount > MaximumSilver => WarehouseMoneyStatus.BalanceLimit,
            _ => WarehouseMoneyStatus.Applied
        };
        var nextWallet = status == WarehouseMoneyStatus.Applied
            ? operation == WarehouseMoneyOperation.Deposit ? state.WalletSilver - amount : state.WalletSilver + amount
            : state.WalletSilver;
        var nextStored = status == WarehouseMoneyStatus.Applied
            ? operation == WarehouseMoneyOperation.Deposit ? state.StoredSilver + amount : state.StoredSilver - amount
            : state.StoredSilver;
        var nextWalletRevision = status == WarehouseMoneyStatus.Applied
            ? checked(state.WalletRevision + 1)
            : state.WalletRevision;
        var auditId = await InsertEvidenceAsync(
            connection, transaction, principal, aggregate, operationBytes, requestHash,
            operation, amount, status, state, nextWallet, nextStored,
            nextWalletRevision, cancellationToken);

        if (status == WarehouseMoneyStatus.Applied)
        {
            await using (var update = new NpgsqlCommand(
                """
                UPDATE public.character_base
                SET "Money" = @wallet,
                    warehouse_silver = @stored,
                    wallet_revision = @revision
                WHERE id = @characterId AND account_id = @accountId
                  AND "Money" = @walletBefore
                  AND warehouse_silver = @storedBefore
                  AND wallet_revision = @revisionBefore;
                """, connection, transaction))
            {
                update.Parameters.AddWithValue("wallet", nextWallet);
                update.Parameters.AddWithValue("stored", nextStored);
                update.Parameters.AddWithValue("revision", nextWalletRevision);
                update.Parameters.AddWithValue("characterId", subject.CharacterId);
                update.Parameters.AddWithValue("accountId", subject.AccountId);
                update.Parameters.AddWithValue("walletBefore", state.WalletSilver);
                update.Parameters.AddWithValue("storedBefore", state.StoredSilver);
                update.Parameters.AddWithValue("revisionBefore", state.WalletRevision);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new InvalidDataException("The warehouse wallet update was not exact.");
            }

            await using var ledger = new NpgsqlCommand(
                """
                INSERT INTO public.character_currency_ledger (
                    command_inbox_id, account_id, character_id, wallet_revision,
                    currency_code, delta, balance_before, balance_after, reason_code)
                VALUES (@inboxId, @accountId, @characterId, @revision,
                    'silver', @delta, @before, @after, 'warehouse_money');
                """, connection, transaction);
            ledger.Parameters.AddWithValue("inboxId", auditId.InboxId);
            ledger.Parameters.AddWithValue("accountId", subject.AccountId);
            ledger.Parameters.AddWithValue("characterId", subject.CharacterId);
            ledger.Parameters.AddWithValue("revision", nextWalletRevision);
            ledger.Parameters.AddWithValue("delta", (long)nextWallet - state.WalletSilver);
            ledger.Parameters.AddWithValue("before", (long)state.WalletSilver);
            ledger.Parameters.AddWithValue("after", (long)nextWallet);
            if (await ledger.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidDataException("The warehouse currency ledger was not inserted.");
        }

        await transaction.CommitAsync(cancellationToken);
        return new(status, nextWallet, nextStored, nextWalletRevision);
    }

    private static async Task<LockedWallet?> LockCharacterAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        CommandSubject subject, int realmId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT "Money", warehouse_silver, wallet_revision
            FROM public.character_base
            WHERE account_id = @accountId AND id = @characterId
              AND server_id = @realmId AND lifecycle_state = 'active'
            FOR UPDATE;
            """, connection, transaction);
        command.Parameters.AddWithValue("accountId", subject.AccountId);
        command.Parameters.AddWithValue("characterId", subject.CharacterId);
        command.Parameters.AddWithValue("realmId", realmId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var state = new LockedWallet(reader.GetInt32(0), checked((int)reader.GetInt64(1)), reader.GetInt64(2));
        if (state.WalletSilver < 0 || state.StoredSilver < 0 || state.WalletRevision < 0)
            throw new InvalidDataException("The warehouse wallet state is invalid.");
        return state;
    }

    private static async Task<(byte[] RequestHash, int WalletSilver, int StoredSilver, long WalletRevision, WarehouseMoneyStatus Status)?> ReadInboxAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string principal, string aggregate, byte[] operationId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT request_hash, result_payload::text
            FROM public.command_inbox
            WHERE principal_type='account' AND principal_key=@principal
              AND aggregate_type='character' AND aggregate_key=@aggregate
              AND command_family='warehouse_money' AND operation_id=@operationId
            FOR UPDATE;
            """, connection, transaction);
        command.Parameters.AddWithValue("principal", principal);
        command.Parameters.AddWithValue("aggregate", aggregate);
        command.Parameters.Add("operationId", NpgsqlDbType.Bytea).Value = operationId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var payload = JsonDocument.Parse(reader.GetString(1)).RootElement;
        return (reader.GetFieldValue<byte[]>(0),
            payload.GetProperty("walletSilver").GetInt32(),
            payload.GetProperty("storedSilver").GetInt32(),
            payload.GetProperty("walletRevision").GetInt64(),
            Enum.Parse<WarehouseMoneyStatus>(payload.GetProperty("status").GetString()!, ignoreCase: true));
    }

    private static async Task<(long InboxId, long AuditId)> InsertEvidenceAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string principal, string aggregate, byte[] operationId, byte[] requestHash,
        WarehouseMoneyOperation operation, int amount, WarehouseMoneyStatus status,
        LockedWallet before, int walletAfter, int storedAfter, long revisionAfter,
        CancellationToken cancellationToken)
    {
        var requestJson = JsonSerializer.Serialize(new { operation, amount });
        var resultJson = JsonSerializer.Serialize(new
        {
            status = status.ToString(), walletSilver = walletAfter, storedSilver = storedAfter,
            walletRevision = revisionAfter
        });
        var resultHash = SHA256.HashData(Encoding.UTF8.GetBytes(resultJson));
        long auditId;
        await using (var audit = new NpgsqlCommand(
            """
            INSERT INTO public.command_audit (
              principal_type, principal_key, aggregate_type, aggregate_key,
              command_family, operation_id, request_hash, outcome_code, detail_payload)
            VALUES ('account', @principal, 'character', @aggregate, 'warehouse_money',
              @operationId, @requestHash, @outcome, @payload)
            RETURNING id;
            """, connection, transaction))
        {
            audit.Parameters.AddWithValue("principal", principal);
            audit.Parameters.AddWithValue("aggregate", aggregate);
            audit.Parameters.Add("operationId", NpgsqlDbType.Bytea).Value = operationId;
            audit.Parameters.Add("requestHash", NpgsqlDbType.Bytea).Value = requestHash;
            audit.Parameters.AddWithValue("outcome", status.ToString().ToLowerInvariant());
            audit.Parameters.Add("payload", NpgsqlDbType.Jsonb).Value = requestJson;
            auditId = (long)(await audit.ExecuteScalarAsync(cancellationToken) ?? 0L);
        }
        await using var inbox = new NpgsqlCommand(
            """
            INSERT INTO public.command_inbox (
              principal_type, principal_key, aggregate_type, aggregate_key,
              command_family, operation_id, request_hash, result_contract_version,
              result_code, result_payload, result_hash, audit_id, retention_policy)
            VALUES ('account', @principal, 'character', @aggregate, 'warehouse_money',
              @operationId, @requestHash, 1, @resultCode, @payload, @resultHash,
              @auditId, 'permanent') RETURNING id;
            """, connection, transaction);
        inbox.Parameters.AddWithValue("principal", principal);
        inbox.Parameters.AddWithValue("aggregate", aggregate);
        inbox.Parameters.Add("operationId", NpgsqlDbType.Bytea).Value = operationId;
        inbox.Parameters.Add("requestHash", NpgsqlDbType.Bytea).Value = requestHash;
        inbox.Parameters.AddWithValue("resultCode", status.ToString().ToLowerInvariant());
        inbox.Parameters.Add("payload", NpgsqlDbType.Jsonb).Value = resultJson;
        inbox.Parameters.Add("resultHash", NpgsqlDbType.Bytea).Value = resultHash;
        inbox.Parameters.AddWithValue("auditId", auditId);
        var inboxId = (long)(await inbox.ExecuteScalarAsync(cancellationToken) ?? 0L);
        return (inboxId, auditId);
    }

    private sealed record LockedWallet(int WalletSilver, int StoredSilver, long WalletRevision);
}
