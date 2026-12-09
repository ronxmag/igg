using Godswar.Server.Application.Accounts;
using Godswar.Server.Game.WorldInstances;
using Godswar.Server.Networking;

namespace Godswar.Server.Game;

internal sealed partial class GameSessionRegistry
{
    // O48: the viewer's monster-visibility gate is held only for the length
    // of another delivery (one queue admission or one visibility change), so
    // with network.coalesce_cosmetic = 1 a busy gate is tried again a few
    // times, 5 ms apart, before the old rule applies. On the rig every
    // cast-start disconnect was this race, with the viewer's queue empty.
    private const int CastStartGateAttempts = 4;
    private static readonly TimeSpan CastStartGateRetryDelay =
        TimeSpan.FromMilliseconds(5);

    // O52: a protocol-check seam compiled in every build (not only Debug),
    // so the Release ProtocolChecks gate can run the O48 "gate freed within
    // the retries" case. Only the checks set it (by reflection); on a live
    // server it is always null, so this is one null test on the busy-gate
    // retry path, which then waits 5 ms anyway. Nothing else changes.
    private Action<ClientSession>?
        _protocolCheckOnCastStartGateBusy = null;

    private void InvokeProtocolCheckOnCastStartGateBusy(
        ClientSession viewer) =>
        _protocolCheckOnCastStartGateBusy?.Invoke(viewer);

    internal async Task<bool>
        DeliverMonsterCastStartToViewerAdmissionAsync(
            ClientSession session,
            byte mapId,
            uint monsterId,
            ReadOnlyMemory<byte> packet,
            uint expectedSpawnGeneration,
            CancellationToken cancellationToken,
            string label)
    {
        if (!TryCaptureMonsterCastStartSource(
                session,
                mapId,
                out var runtime,
                out var source,
                out var sourceLife))
        {
            return false;
        }

        var attempts = CosmeticEgressRates.SkipBusyViewerCastStart
            ? CastStartGateAttempts
            : 1;
        MonsterCastStartAdmissionOutcome outcome;
        ClientSession? claimedDisconnect;
        Task completion;
        CastStartEgressDiagnostic diagnostic;
        for (var attempt = 1; ; attempt++)
        {
            outcome = TryAdmitMonsterCastStartExact(
                runtime,
                source,
                sourceLife,
                source,
                sourceLife,
                monsterId,
                expectedSpawnGeneration,
                [packet],
                otherViewer: false,
                retryBusyGate: attempt < attempts,
                cancellationToken,
                out claimedDisconnect,
                out completion,
                out diagnostic);
            if (outcome != MonsterCastStartAdmissionOutcome.GateBusyRetry)
            {
                break;
            }
            InvokeProtocolCheckOnCastStartGateBusy(session);
            // No token: the next attempt returns Canceled itself.
            await Task.Delay(CastStartGateRetryDelay);
        }

        CastStartEgressDiagnostics.Report(session, label, diagnostic);
        if (claimedDisconnect is not null)
        {
            CompleteClaimedExactStatusDisconnect(claimedDisconnect);
        }
        if (!WasMonsterCastStartOwned(outcome))
        {
            return false;
        }

        ObserveExactAdmissionCompletion(session, completion, label);
        return true;
    }

    internal async Task<int>
        BroadcastMonsterCastStartToViewersAdmissionAsync(
            ClientSession sourceSession,
            byte mapId,
            uint monsterId,
            ReadOnlyMemory<byte> packet,
            uint expectedSpawnGeneration,
            CancellationToken cancellationToken,
            string label)
    {
        if (!TryCaptureMonsterCastStartSource(
                sourceSession,
                mapId,
                out var runtime,
                out var source,
                out var sourceLife))
        {
            return 0;
        }

        var recipients = CaptureMonsterAttackPublicationRecipients(
            runtime,
            InvokeWorldOwner(
                runtime,
                static map => map.Snapshot(),
                cancellationToken));
        var admitted = 0;
        // One retry budget for the whole broadcast (3 waits of 5 ms), so a
        // crowd of busy viewers never holds the caster's cast start longer.
        var retryBudget = CastStartGateAttempts - 1;
        foreach (var recipient in recipients)
        {
            if (ReferenceEquals(
                    recipient.Context.Session,
                    sourceSession))
            {
                continue;
            }

            try
            {
                var switchOn = CosmeticEgressRates.SkipBusyViewerCastStart;
                MonsterCastStartAdmissionOutcome outcome;
                ClientSession? claimedDisconnect;
                Task completion;
                CastStartEgressDiagnostic diagnostic;
                while (true)
                {
                    outcome = TryAdmitMonsterCastStartExact(
                        runtime,
                        recipient.Context,
                        recipient.LifeRevision,
                        source,
                        sourceLife,
                        monsterId,
                        expectedSpawnGeneration,
                        [packet],
                        otherViewer: true,
                        retryBusyGate: switchOn && retryBudget > 0,
                        cancellationToken,
                        out claimedDisconnect,
                        out completion,
                        out diagnostic);
                    if (outcome !=
                        MonsterCastStartAdmissionOutcome.GateBusyRetry)
                    {
                        break;
                    }
                    retryBudget--;
                    InvokeProtocolCheckOnCastStartGateBusy(
                        recipient.Context.Session);
                    // No token: the next attempt returns Canceled itself.
                    await Task.Delay(CastStartGateRetryDelay);
                }

                CastStartEgressDiagnostics.Report(
                    recipient.Context.Session,
                    label,
                    diagnostic);
                if (claimedDisconnect is not null)
                {
                    CompleteClaimedExactStatusDisconnect(
                        claimedDisconnect);
                }

                if (WasMonsterCastStartOwned(outcome))
                {
                    ObserveExactAdmissionCompletion(
                        recipient.Context.Session,
                        completion,
                        label);
                    admitted++;
                }
            }
            catch (Exception error) when (
                error is not OperationCanceledException)
            {
                if (TryClaimExactMedusaPublicationPairDisconnect(
                        source,
                        sourceLife,
                        recipient.Context,
                        recipient.LifeRevision,
                        out var claimedRecipient))
                {
                    CompleteClaimedExactStatusDisconnect(
                        claimedRecipient);
                }
            }
        }

        return admitted;
    }

    private MonsterCastStartAdmissionOutcome
        TryAdmitMonsterCastStartExact(
            WorldInstanceRuntime runtime,
            GameSessionContext recipient,
            long recipientLifeRevision,
            GameSessionContext source,
            long sourceLifeRevision,
            uint monsterId,
            uint expectedSpawnGeneration,
            IReadOnlyList<ReadOnlyMemory<byte>> packets,
            bool otherViewer,
            bool retryBusyGate,
            CancellationToken cancellationToken,
            out ClientSession? claimedDisconnect,
            out Task completion,
            out CastStartEgressDiagnostic diagnostic)
    {
        claimedDisconnect = null;
        completion = Task.CompletedTask;
        diagnostic = default;
        // O48: another player's cast-start animation is cosmetic for this
        // viewer. With network.coalesce_cosmetic = 1 a busy viewer (its
        // monster-visibility gate held by another delivery, or its reliable
        // queue at or past half full, or full) skips this one frame instead
        // of being disconnected. The caster's own frame (self path) and every
        // result/damage/HP/death frame keep the fail-closed rule.
        var skipBusyViewer = otherViewer &&
            CosmeticEgressRates.SkipBusyViewerCastStart;
        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return MonsterCastStartAdmissionOutcome.Canceled;
            }
            if (!TryResolveExactMedusaPublicationContextLocked(
                    runtime,
                    recipient,
                    recipientLifeRevision,
                    out recipient) ||
                !TryResolveExactMedusaPublicationContextLocked(
                    runtime,
                    source,
                    sourceLifeRevision,
                    out source))
            {
                return MonsterCastStartAdmissionOutcome.MembershipStale;
            }

            var leaseOutcome = runtime.Map
                .TryAcquireMonsterCastStartDeliveryLease(
                    recipient.Session,
                    monsterId,
                    expectedSpawnGeneration,
                    out var lease);
            if (leaseOutcome != MonsterCastStartLeaseOutcome.Acquired ||
                lease is null)
            {
                if (leaseOutcome == MonsterCastStartLeaseOutcome.Busy)
                {
                    if (retryBusyGate)
                    {
                        return MonsterCastStartAdmissionOutcome
                            .GateBusyRetry;
                    }
                    if (skipBusyViewer)
                    {
                        diagnostic = CastStartEgressDiagnostic.Skip(
                            CastStartEgressReason.VisibilityGateBusy,
                            recipient.Session);
                        return MonsterCastStartAdmissionOutcome
                            .SkippedBusyViewer;
                    }
                    if (recipient.Session.TryClaimDisconnect())
                    {
                        claimedDisconnect = recipient.Session;
                        diagnostic = CastStartEgressDiagnostic.FailClosed(
                            CastStartEgressReason.VisibilityGateBusy,
                            recipient.Session);
                    }
                }
                return MonsterCastStartAdmissionOutcome.MembershipStale;
            }

            try
            {
                if (skipBusyViewer &&
                    !CastStartEgressDiagnostics.HasCosmeticHeadroom(
                        recipient.Session))
                {
                    // Leave the second half of the queue to frames that
                    // must arrive (damage, HP, deaths), so a cosmetic frame
                    // never pushes the next critical one into a disconnect.
                    diagnostic = CastStartEgressDiagnostic.Skip(
                        CastStartEgressReason.QueueHalfFull,
                        recipient.Session);
                    return MonsterCastStartAdmissionOutcome
                        .SkippedBusyViewer;
                }

                var outcome = runtime.Map.TryAdmitMonsterCastStart(
                    recipient,
                    source,
                    packets,
                    cancellationToken,
                    out completion);
                // This lease is a visibility-transition fence only; cast
                // start supplies no health/reconciliation mutations. Avoid
                // the general lease Commit allocation after egress owns the
                // packet batch.
                if (outcome ==
                        MonsterCastStartAdmissionOutcome.AdmittedTerminal &&
                    recipient.Session.TryClaimDisconnect())
                {
                    claimedDisconnect = recipient.Session;
                }
                else if (outcome ==
                         MonsterCastStartAdmissionOutcome.AdmissionFailed)
                {
                    if (skipBusyViewer &&
                        !recipient.Session.IsReliableEgressTerminal)
                    {
                        diagnostic = CastStartEgressDiagnostic.Skip(
                            CastStartEgressReason.QueueFull,
                            recipient.Session);
                        return MonsterCastStartAdmissionOutcome
                            .SkippedBusyViewer;
                    }
                    if (recipient.Session.TryClaimDisconnect())
                    {
                        claimedDisconnect = recipient.Session;
                        diagnostic = CastStartEgressDiagnostic.FailClosed(
                            CastStartEgressReason.QueueFull,
                            recipient.Session);
                    }
                }
                return outcome;
            }
            finally
            {
                lease.Release();
            }
        }
    }

    private static bool WasMonsterCastStartOwned(
        MonsterCastStartAdmissionOutcome outcome) => outcome is
        MonsterCastStartAdmissionOutcome.Admitted or
        MonsterCastStartAdmissionOutcome.AdmittedTerminal;

    private bool TryCaptureMonsterCastStartSource(
        ClientSession session,
        byte mapId,
        out WorldInstanceRuntime runtime,
        out GameSessionContext source,
        out long lifeRevision)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(session, out source!) &&
                !session.IsDisconnected &&
                source.WorldReady &&
                source.MapId == mapId &&
                TryGetWorldInstance(source, out runtime!) &&
                _playerLifeRevisions.TryGetValue(
                    session,
                    out lifeRevision))
            {
                return true;
            }
        }

        runtime = null!;
        source = null!;
        lifeRevision = -1;
        return false;
    }

}
