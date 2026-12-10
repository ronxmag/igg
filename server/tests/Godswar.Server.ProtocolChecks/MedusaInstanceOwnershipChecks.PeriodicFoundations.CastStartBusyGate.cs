using Godswar.Server.Application.Accounts;
using Godswar.Server.Application.Rates;
using Godswar.Server.Game;
using Godswar.Server.Protocol;

namespace Godswar.Server.ProtocolChecks;

internal static partial class MedusaInstanceOwnershipChecks
{
    // O52: the O48 checks were nested in Debug-only blocks of the Medusa
    // ownership check, so the Release gate never ran them. They are now one
    // top-level check, compiled in every build; the one server seam they use
    // (_protocolCheckOnCastStartGateBusy) exists in Release too.
    public const string CastStartBusyGateCheckName =
        "O48 cast-start busy-gate coalescing (network.coalesce_cosmetic)";

    public static async Task RunCastStartBusyGateAsync()
    {
        await CheckCastStartBusyGateAsync();
        await CheckHeldViewerTransitionDoesNotDelayCastStartAsync(coalesceCosmetic: false); // O48: the old fail-closed rule
        await CheckHeldViewerTransitionDoesNotDelayCastStartAsync(coalesceCosmetic: true); // O48: skip, no disconnect
    }

    // O48: a viewer whose monster-visibility gate is held by another delivery when a party member's cast-start arrives.
    // Switch 0 keeps the old fail-closed disconnect; switch 1 tries again for 4 x 5 ms, then skips the frame for that
    // viewer (no disconnect); a gate freed within the retries still gets the frame.
    private static async Task CheckCastStartBusyGateAsync()
    {
        await CheckCastStartBusyGateCaseAsync(switchOn: false, releaseAfterMs: null);
        await CheckCastStartBusyGateCaseAsync(switchOn: true, releaseAfterMs: null);
        await CheckCastStartBusyGateCaseAsync(switchOn: true, releaseAfterMs: 6);
    }

    /// <summary>O48: sets network.coalesce_cosmetic for one check and restores the previous rates.</summary>
    private static IDisposable CosmeticEgressSwitch(bool on)
    {
        var previous = ServerRates.Current;
        var values = previous.Values.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        values[CosmeticEgressRateKeys.CoalesceCosmetic] = on ? 1m : 0m;
        ServerRates.Install(ServerRatesSnapshot.Create(values, previous.Revision + 1, DateTimeOffset.UtcNow,
            "o48-check", "test"));
        return new RatesRestore(previous);
    }

    private sealed class RatesRestore(ServerRatesSnapshot previous) : IDisposable
    {
        public void Dispose() => ServerRates.Install(previous);
    }

    private static readonly System.Reflection.FieldInfo CastStartGateBusyHook =
        typeof(GameSessionRegistry).GetField("_protocolCheckOnCastStartGateBusy",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) ??
        throw new InvalidOperationException("The O48 cast-start busy-gate seam was not found."); // O52

    // releaseAfterMs: null = the gate stays held; any value = released at the first busy retry (deterministic hook).
    private static async Task CheckCastStartBusyGateCaseAsync(bool switchOn, int? releaseAfterMs)
    {
        var previous = ServerRates.Current;
        var values = previous.Values.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        values[CosmeticEgressRateKeys.CoalesceCosmetic] = switchOn ? 1m : 0m;
        ServerRates.Install(ServerRatesSnapshot.Create(values, previous.Revision + 1, DateTimeOffset.UtcNow,
            "o48-check", "test"));
        await using var fixture = await MonsterPlayerHitFixture.CreateAsync("E1-Elite", 102);
        await using var observerSocket = await RuntimePolicySessionSocket.CreateAsync();
        var observer = JoinMedusaHandlerMember(fixture, observerSocket.Session, characterId: 102);
        await PrepareMedusaMonsterVisibilityAsync(fixture.Registry, observerSocket.Session, observer);
        await DrainMedusaPacketsAsync(fixture.Socket);
        await DrainMedusaPacketsAsync(observerSocket);
        try
        {
            var held = await fixture.Map.AcquireMonsterViewerDeliveryLeaseAsync(observerSocket.Session,
                fixture.Source.ObjectId, CancellationToken.None) ??
                throw new InvalidOperationException("observer visibility lease unavailable");
            var released = false;
            if (releaseAfterMs is not null)
            {
                CastStartGateBusyHook.SetValue(fixture.Registry, (Action<Godswar.Server.Networking.ClientSession>)(viewer =>
                {
                    if (!released && ReferenceEquals(viewer, observerSocket.Session))
                    {
                        released = true;
                        held.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                }));
            }
            var skippedBefore = CastStartEgressDiagnostics.SkippedTotal;
            int admitted;
            try
            {
                admitted = await fixture.Registry.BroadcastMonsterCastStartToViewersAdmissionAsync(
                    fixture.Socket.Session, fixture.Character.CurrentMap, fixture.Source.ObjectId,
                    MedusaTestPacket(Opcodes.SkillCast), fixture.Source.SpawnGeneration, CancellationToken.None,
                    "O48CastStartBusyGate");
            }
            finally
            {
                CastStartGateBusyHook.SetValue(fixture.Registry, null);
                if (!released) await held.DisposeAsync();
            }
            var skipped = CastStartEgressDiagnostics.SkippedTotal - skippedBefore;
            if (!switchOn)
            {
                await observerSocket.Session.TerminalCleanupCompletion.WaitAsync(TimeSpan.FromSeconds(2));
            }
            var expectDisconnect = !switchOn;
            var expectAdmitted = releaseAfterMs is null ? 0 : 1;
            Check.True(
                admitted == expectAdmitted &&
                skipped == (switchOn && releaseAfterMs is null ? 1 : 0) &&
                observerSocket.Session.IsDisconnected == expectDisconnect &&
                !fixture.Socket.Session.IsDisconnected,
                $"O48 cast-start to a viewer with a busy visibility gate (switch {(switchOn ? 1 : 0)}, " +
                $"gate {(releaseAfterMs is null ? "held" : "freed within the retries")}): " +
                (switchOn
                    ? releaseAfterMs is null ? "skipped for that viewer, no disconnect" : "delivered after a retry"
                    : "the old fail-closed disconnect") +
                $" (admitted={admitted}, skipped={skipped}, observerDisconnected={observerSocket.Session.IsDisconnected})");
        }
        finally
        {
            fixture.Registry.Remove(observerSocket.Session);
            ServerRates.Install(previous);
        }
    }
}
