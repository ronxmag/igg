using Godswar.Server.Application.Characters;
using Godswar.Server.Application.Commands;
using Godswar.Server.Domain.World.Instances;

namespace Godswar.Server.Application.WorldInstances;

/// <summary>TITAN-FERRY: one paid crossing (the debit, and its refund if the move is refused). Modelled on WonderlandBlackmarketRequest.</summary>
internal sealed record TitanFerryRequest(Guid OperationId, CommandSubject Subject, PlayerOwnershipFence Ownership,
    RealmId Realm, WorldInstanceId Instance, int TargetIsle, int Function, int Cost)
{
    public bool IsValid => OperationId != Guid.Empty && Subject.AccountId > 0 && Subject.CharacterId > 0 &&
        Ownership.IsValid && Realm.Value > 0 && Instance.Value != Guid.Empty && TargetIsle is >= 2 and <= 9 &&
        Function is >= TitanFerryPolicy.PlainFunction and <= TitanFerryPolicy.HpMpFunction && Cost > 0;
}

internal enum TitanFerryStatus { Committed, InsufficientSilver, NotEligible, OwnershipLost, Unavailable }
internal sealed record TitanFerryReceipt(TitanFerryStatus Status, int Silver, long WalletRevision)
{
    public bool Succeeded => Status == TitanFerryStatus.Committed;
}

internal interface ITitanFerryStore
{
    Task<TitanFerryReceipt> ChargeAsync(TitanFerryRequest request, CancellationToken token);
    Task<TitanFerryReceipt> RefundAsync(TitanFerryRequest request, CancellationToken token);
}
