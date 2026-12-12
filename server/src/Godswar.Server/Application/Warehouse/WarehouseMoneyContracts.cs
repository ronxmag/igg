using Godswar.Server.Application.Characters;
using Godswar.Server.Application.Commands;

namespace Godswar.Server.Application.Warehouse;

internal enum WarehouseMoneyOperation : byte
{
    Deposit = 1,
    Withdraw = 2
}

internal enum WarehouseMoneyStatus : byte
{
    Applied = 1,
    InvalidAmount = 2,
    InsufficientFunds = 3,
    InsufficientStorage = 4,
    BalanceLimit = 5,
    Conflict = 6
}

internal sealed record WarehouseMoneyResult(
    WarehouseMoneyStatus Status,
    int WalletSilver,
    int StoredSilver,
    long WalletRevision)
{
    public bool Succeeded => Status == WarehouseMoneyStatus.Applied;
}

internal interface IWarehouseMoneyCommandExecutor
{
    Task<WarehouseMoneyResult> ExecuteAsync(
        CommandSubject subject,
        PlayerOwnershipFence ownership,
        int realmId,
        Guid operationId,
        WarehouseMoneyOperation operation,
        int amount,
        CancellationToken cancellationToken = default);
}
