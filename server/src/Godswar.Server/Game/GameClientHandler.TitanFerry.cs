using System.Buffers.Binary;
using Godswar.Server.Application.Characters;
using Godswar.Server.Application.Commands;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;

namespace Godswar.Server.Game;

// TITAN-FERRY (the admin 27 Nov, ei3 option A): the Titan Ferryman at the Isle 1 landing takes a paid crossing back to the
// furthest isle the party reached this run. Modelled step for step on the Wonderland Blackmarket
// (GameClientHandler.WonderlandBlackmarket.cs / WonderlandTransportDialog.cs): a single-use dialog context, then the
// durable debit first, then the move, and a refund of exactly that debit if the move is refused.
internal sealed partial class GameClientHandler
{
    private TitanFerryDialogContext? _titanFerryDialog;

    /// <summary>The prices are frozen when the dialog opens: what the player was told is what is charged.</summary>
    private sealed record TitanFerryDialogContext(uint NpcId, int CharacterId, WorldInstanceId InstanceId,
        PlayerOwnershipFence Ownership, long LifeRevision, DateTimeOffset ExpiresAt, int PlainCost, int HpCost, int HpMpCost)
    {
        public int CostOf(int function) => function switch
        {
            TitanFerryPolicy.PlainFunction => PlainCost,
            TitanFerryPolicy.HpFunction => HpCost,
            TitanFerryPolicy.HpMpFunction => HpMpCost,
            _ => 0
        };
    }

    private async Task<bool> TryHandleTitanFerryNpcOpenAsync(GamePacket packet, NpcSpawnDefinition npc,
        CancellationToken cancellationToken)
    {
        if (!TitanFerryPolicy.IsFerry(npc)) return false;
        _titanFerryDialog = null;
        if (!TitanFerryPolicy.IsEnabled) // switched off after this map was loaded: the plain description
        {
            await SendNpcDescriptionOpenAsync(npc, cancellationToken);
            return true;
        }
        if (_character?.CurrentMap != TitanIslesPolicy.MapId || !CanInteractWithTitanFerry(npc) ||
            !TryCaptureCurrentPlayerOwnership(out var ownership) ||
            !_registry.TryGetPlayerLifeRevision(_session, out var lifeRevision)) return true;
        if (!_registry.TryResolveTitanFerry(_session, out var instanceId, out _))
        {
            // No live run (it has ended, or this is not a run of the Isles): say so instead of staying silent.
            await _session.SendAsync(PacketBuilder.CenteredRedAnnouncement(TitanFerryPolicy.NotReadyNote),
                cancellationToken, "TitanFerryNoRun");
            return true;
        }
        var dialog = new TitanFerryDialogContext(npc.InteractionId, _character.Id, instanceId, ownership, lifeRevision,
            DateTimeOffset.UtcNow + TitanFerryPolicy.DialogLifetime, TitanFerryPolicy.Cost(TitanFerryPolicy.PlainFunction),
            TitanFerryPolicy.Cost(TitanFerryPolicy.HpFunction), TitanFerryPolicy.Cost(TitanFerryPolicy.HpMpFunction));
        _titanFerryDialog = dialog;
        await _session.SendAsync(PacketBuilder.NpcDialogOpenAck(npc.InteractionId, TitanFerryPolicy.Functions, npc.NpcKey),
            cancellationToken, "TitanFerryOpenAck");
        // The button labels carry no price (the prices are hot rates), so say the current ones.
        await _session.SendAsync(PacketBuilder.CenteredRedAnnouncement(TitanFerryPolicy.PriceLine(dialog.PlainCost, dialog.HpCost, dialog.HpMpCost)), cancellationToken,
            "TitanFerryPrices");
        Console.WriteLine($"[titan-ferry] open character={_character.Name} npc={npc.InteractionId}");
        return true;
    }

    private bool CanInteractWithTitanFerry(NpcSpawnDefinition npc)
    {
        if (_character?.CurrentMap != TitanIslesPolicy.MapId || _character.CurrentHp <= 0) return false;
        var dx = (double)_character.PositionX - npc.X;
        var dz = (double)_character.PositionZ - npc.Z;
        var distanceSquared = dx * dx + dz * dz;
        return double.IsFinite(distanceSquared) &&
            distanceSquared <= TitanFerryPolicy.InteractionRadius * TitanFerryPolicy.InteractionRadius;
    }

    private async Task<bool> TryHandleTitanFerryActionAsync(GamePacket packet, uint npcId, int dialogIndex, int subId,
        CancellationToken cancellationToken)
    {
        if (_character?.CurrentMap != TitanIslesPolicy.MapId || !TryResolveMapNpc(npcId, out var npc) ||
            !TitanFerryPolicy.IsFerry(npc)) return false;
        // Only the initialized native header is an action (the rest of the 92-byte request is client stack bytes).
        if (!TitanFerryPolicy.IsEnabled || !TitanFerryPolicy.Functions.Contains(dialogIndex) || packet.Length != 92 ||
            packet.Buffer.Length != 92 || subId != -1 ||
            BinaryPrimitives.ReadInt32LittleEndian(packet.Buffer.AsSpan(12)) != dialogIndex ||
            _titanFerryDialog is not { } context || context.NpcId != npcId || context.CharacterId != _character.Id ||
            context.ExpiresAt <= DateTimeOffset.UtcNow || !RevalidateCurrentPlayerOwnership(context.Ownership) ||
            !CanInteractWithTitanFerry(npc) ||
            !_registry.TryGetPlayerLifeRevision(_session, out var lifeRevision) || lifeRevision != context.LifeRevision ||
            !_registry.TryResolveTitanFerry(_session, out var instanceId, out var targetIsle) ||
            instanceId != context.InstanceId)
            return true;
        _titanFerryDialog = null;
        await HandleTitanFerryCrossingAsync(npc, dialogIndex, instanceId, targetIsle, context.CostOf(dialogIndex),
            context.Ownership, lifeRevision, cancellationToken);
        return true;
    }

    private async Task HandleTitanFerryCrossingAsync(NpcSpawnDefinition npc, int dialogIndex, WorldInstanceId instanceId,
        int targetIsle, int cost, PlayerOwnershipFence ownership, long expectedLife, CancellationToken cancellationToken)
    {
        if (_account is null || _character is null) return;
        if (targetIsle < 2)
        {
            // Nothing to sell: the party has not gone beyond the first isle. No charge.
            await _session.SendAsync(PacketBuilder.CenteredRedAnnouncement(TitanFerryPolicy.NothingFurtherNote),
                cancellationToken, "TitanFerryNothingFurther");
            return;
        }
        var store = _registry.TitanFerry;
        if (store is null || _pendingMapTransition is not null || !_registered || !_worldPresenceAnnounced)
        {
            await _session.SendAsync(PacketBuilder.CenteredRedAnnouncement(TitanFerryPolicy.NotReadyNote),
                cancellationToken, "TitanFerryNotReady");
            return;
        }
        var target = TitanIslesPolicy.Landing(targetIsle);
        var request = new TitanFerryRequest(Guid.NewGuid(), new CommandSubject(_account.Id, _character.Id), ownership,
            _processRealmId, instanceId, targetIsle, dialogIndex, cost);
        var receipt = await ChargeTitanFerryAsync(store, request);
        Console.WriteLine($"[titan-ferry] character={_character.Name} function={dialogIndex} isle={targetIsle} " +
            $"cost={request.Cost} status={receipt.Status}");
        if (!receipt.Succeeded)
        {
            if (RevalidateCurrentPlayerOwnership(ownership))
            {
                if (receipt.Status == TitanFerryStatus.InsufficientSilver)
                    // The Blackmarket's own "You don't have enough silver coins" result (141), a line in the client Lua.
                    await _session.SendAsync(PacketBuilder.CapturedNpcFunctionActionResponse(npc.InteractionId,
                        WonderlandTransportProtocol.BlackmarketResultDialogIndex, [0, 141]), cancellationToken,
                        "TitanFerryInsufficientSilver");
                else
                    await _session.SendAsync(PacketBuilder.CenteredRedAnnouncement(TitanFerryPolicy.NotReadyNote),
                        cancellationToken, "TitanFerryUnavailable");
            }
            return;
        }

        var outcome = SceneTransitionOutcome.RejectedWithoutRelocation;
        var originalHp = _character.CurrentHp;
        var originalMp = _character.CurrentMp;
        var healed = false;
        long healedRevision = -1;
        try
        {
            // The dialog was consumed before the debit: complete this accepted service independently of a cancelled read loop.
            if (!IsServiceCurrent()) return;
            await ReloadTitanFerryWalletAsync(ownership, CancellationToken.None);
            if (!IsServiceCurrent()) return;
            lock (_character.VitalsSync)
            {
                if (_character.CurrentHp <= 0) return;
                originalHp = _character.CurrentHp;
                originalMp = _character.CurrentMp;
                if (dialogIndex is TitanFerryPolicy.HpFunction or TitanFerryPolicy.HpMpFunction)
                {
                    _character.CurrentHp = _character.MaxHp;
                    if (dialogIndex == TitanFerryPolicy.HpMpFunction) _character.CurrentMp = _character.MaxMp;
                    _character.MarkVitalsChanged();
                    healedRevision = _character.VitalsRevision;
                    healed = true;
                }
            }
            outcome = await TryBeginSameMapSceneTransitionAsync(target.X, target.Z, $"titan-ferry:{targetIsle}",
                IsServiceCurrent, CancellationToken.None, publishRevivalVitals: healed);
            if (outcome != SceneTransitionOutcome.RejectedWithoutRelocation && !_session.IsDisconnected)
            {
                await _session.SendAsync(BuildLocalPlayerStatusUpdate(), CancellationToken.None, "TitanFerryWallet");
                await _session.SendAsync(PacketBuilder.CenteredRedAnnouncement(
                    $"Titan Ferryman: Isle {targetIsle}. {request.Cost:N0} silver paid."), CancellationToken.None,
                    "TitanFerryArrived");
            }
        }
        catch
        {
            // A send failure after relocation still leaves a durable destination.
            if (_pendingMapTransition is not null && _character.PositionX == target.X && _character.PositionZ == target.Z)
                outcome = SceneTransitionOutcome.CommittedRequiresReconnect;
            throw;
        }
        finally
        {
            if (outcome == SceneTransitionOutcome.RejectedWithoutRelocation)
            {
                if (healed && _registry.TryGetPlayerLifeRevision(_session, out var currentLife) && currentLife == expectedLife)
                    lock (_character.VitalsSync)
                    {
                        if (_character.CurrentHp > 0 && _character.VitalsRevision == healedRevision)
                        {
                            _character.CurrentHp = originalHp;
                            _character.CurrentMp = originalMp;
                            _character.MarkVitalsChanged();
                        }
                    }
                var refund = await store.RefundAsync(request, CancellationToken.None);
                if (!refund.Succeeded) throw new InvalidDataException("Rejected Titan Ferry relocation could not refund its debit.");
                if (RevalidateCurrentPlayerOwnership(ownership) && !_session.IsDisconnected)
                {
                    await ReloadTitanFerryWalletAsync(ownership, CancellationToken.None);
                    await _session.SendAsync(BuildLocalPlayerStatusUpdate(), CancellationToken.None, "TitanFerryRefund");
                    await _session.SendAsync(PacketBuilder.CenteredRedAnnouncement(TitanFerryPolicy.RefundedNote),
                        CancellationToken.None, "TitanFerryRejected");
                }
            }
        }

        bool IsServiceCurrent() => RevalidateCurrentPlayerOwnership(ownership) && CanInteractWithTitanFerry(npc) &&
            _registry.TryGetPlayerLifeRevision(_session, out var life) && life == expectedLife &&
            _registry.IsTitanFerryRunCurrent(_session, instanceId);
    }

    private async Task ReloadTitanFerryWalletAsync(PlayerOwnershipFence ownership, CancellationToken token)
    {
        var snapshot = await _characterSnapshots.ReadAsync(_account!.Id, _processRealmId, token);
        if (!RevalidateCurrentPlayerOwnership(ownership) || snapshot.Character is not { } character ||
            character.Identity.CharacterId != _character!.Id)
            throw new InvalidDataException("Titan Ferry wallet projection lost its character ownership.");
        _character.Silver = character.Wallet.Silver;
        _registry.UpdateCharacter(_session, _character, advanceWorldRevision: false);
    }

    private static async Task<TitanFerryReceipt> ChargeTitanFerryAsync(ITitanFerryStore store, TitanFerryRequest request)
    {
        try { return await store.ChargeAsync(request, CancellationToken.None); }
        catch
        {
            // Resolve an ambiguous commit by replaying exactly the same durable operation, never by a new debit.
            // If recovery also fails, compensate that operation before propagating the failure.
            try
            {
                var recovered = await store.ChargeAsync(request, CancellationToken.None);
                if (!recovered.Succeeded)
                {
                    var refund = await store.RefundAsync(request, CancellationToken.None);
                    if (!refund.Succeeded && refund.Status != TitanFerryStatus.NotEligible)
                        throw new InvalidDataException("Ambiguous Titan Ferry debit could not be compensated.");
                }
                return recovered;
            }
            catch
            {
                var refund = await store.RefundAsync(request, CancellationToken.None);
                if (!refund.Succeeded && refund.Status != TitanFerryStatus.NotEligible)
                    throw new InvalidDataException("Ambiguous Titan Ferry debit could not be compensated.");
                throw;
            }
        }
    }
}
