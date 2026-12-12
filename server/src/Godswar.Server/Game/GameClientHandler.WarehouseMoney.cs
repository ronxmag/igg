using Godswar.Server.Application.Commands;
using Godswar.Server.Application.Warehouse;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private async Task HandleWarehouseMoneyAsync(
        WarehouseTransferIntent intent,
        GamePacket packet,
        CancellationToken cancellationToken)
    {
        if (_account is null || _character is null ||
            _warehouseMoneyCommands is null ||
            !WarehouseWireProtocol.IsValidMoneyIntent(intent) ||
            _session.IsSecure && !packet.ClientOperationId.HasValue ||
            !TryAuthorizeWarehouseTransfer(out _) ||
            !HasCurrentWarehouseRealmAuthority() ||
            !TryCaptureCurrentPlayerOwnership(out var ownership))
            return;

        var result = await _warehouseMoneyCommands.ExecuteAsync(
            new CommandSubject(_account.Id, _character.Id),
            ownership,
            _processRealmId.Value,
            packet.ClientOperationId ?? Guid.NewGuid(),
            intent.Operation == WarehouseTransferOperation.Deposit
                ? WarehouseMoneyOperation.Deposit
                : WarehouseMoneyOperation.Withdraw,
            intent.Money,
            cancellationToken);
        if (!RevalidateCurrentPlayerOwnership(ownership) || _character is null)
            return;
        if (result.Status == WarehouseMoneyStatus.Conflict)
            return;

        _character.Silver = result.WalletSilver;
        _registry.UpdateCharacter(_session, _character, advanceWorldRevision: false);
        if (result.Succeeded)
        {
            await _session.SendAsync(
                PacketBuilder.WarehouseTransferAcknowledgement(intent),
                cancellationToken,
                "WarehouseMoneyAcknowledgement");
        }
        await _session.SendAsync(
            BuildLocalPlayerStatusUpdate(), cancellationToken, "WarehouseMoneyWallet");
        if (_warehouseSnapshots is not null)
        {
            var snapshot = await _warehouseSnapshots.ReadAsync(
                new CommandSubject(_account.Id, _character.Id), ownership, cancellationToken);
            if (snapshot is not null && RevalidateCurrentPlayerOwnership(ownership))
                await SendWarehouseSnapshotAsync(snapshot, cancellationToken, "WarehouseMoneySnapshot");
        }
        Console.WriteLine($"[warehouse] money op={intent.Operation} character={_character.Id} amount={intent.Money} status={result.Status} wallet={result.WalletSilver} stored={result.StoredSilver}");
    }
}
