using System.Reflection;
using Godswar.Server.Game;
using Godswar.Server.Networking;
using Godswar.Server.Protocol;

namespace Godswar.Server.ProtocolChecks;

internal static partial class MedusaInstanceOwnershipChecks
{
#if DEBUG
    private static readonly FieldInfo MedusaExpirySetupHook =
        RequiredPrivateField(
            typeof(GameSessionRegistry),
            "_protocolCheckBeforeMedusaExpirySetup");

    private static async Task
        CheckMedusaExpiryFaultFailsClosedAfterGateAsync()
    {
        await using var fixture =
            await MedusaPendingCastFixture.CreateAsync("E1-Elite");
        _ = await fixture.Hit.AttackAsync(
            fixture.Hit.CreateAttack(
                fixture.Hit.FindEvent(
                    8_550_000,
                    static resolution => resolution.Hit &&
                        resolution.Damage > 0)));

        // O52: IsDisconnected turns true at TryClaimDisconnect, before the
        // disconnect hook runs, so spinning on it could read gateWasFree
        // before the hook wrote it (about 1 run in 6). Wait for the hook's
        // own result instead.
        var gateProbe = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        AfterMedusaStatusCaptureHook.SetValue(
            fixture.Hit.Registry,
            (Action)(() => throw new InvalidOperationException(
                "simulated expiry projection fault")));
        ExactStatusDisconnectHook.SetValue(
            fixture.Hit.Registry,
            (Action<ClientSession>)(session =>
            {
                if (ReferenceEquals(session, fixture.Hit.Socket.Session))
                {
                    gateProbe.TrySetResult(IsMedusaStatusGateFree(
                        fixture.Hit.Registry,
                        session));
                }
            }));

        try
        {
            var probed = await Task.WhenAny(
                gateProbe.Task,
                Task.Delay(TimeSpan.FromSeconds(4))) == gateProbe.Task;
            var gateWasFree = probed && await gateProbe.Task;
            var disconnected = fixture.Hit.Socket.Session.IsDisconnected;
            Check.True(
                disconnected && gateWasFree,
                "an expiry capture fault disconnects only after the player status gate is released " +
                $"(hook={probed}, disconnected={disconnected}, gate-free={gateWasFree})");
        }
        finally
        {
            AfterMedusaStatusCaptureHook.SetValue(
                fixture.Hit.Registry,
                null);
            ExactStatusDisconnectHook.SetValue(
                fixture.Hit.Registry,
                null);
        }
    }

    private static async Task CheckMedusaExpirySetupFaultFailsClosedAsync()
    {
        await using var fixture =
            await MedusaPendingCastFixture.CreateAsync("E1-Elite");
        var setupInvoked = false;
        var gateWasFree = false;
        MedusaExpirySetupHook.SetValue(
            fixture.Hit.Registry,
            (Action)(() =>
            {
                setupInvoked = true;
                throw new InvalidOperationException(
                    "simulated expiry setup fault");
            }));
        ExactStatusDisconnectHook.SetValue(
            fixture.Hit.Registry,
            (Action<ClientSession>)(session =>
            {
                if (ReferenceEquals(session, fixture.Hit.Socket.Session))
                {
                    gateWasFree = IsMedusaStatusGateFree(
                        fixture.Hit.Registry,
                        session);
                }
            }));

        try
        {
            _ = await fixture.Hit.AttackAsync(
                fixture.Hit.CreateAttack(
                    fixture.Hit.FindEvent(
                        8_557_000,
                        static resolution => resolution.Hit &&
                            resolution.Damage > 0)));
            var packets = await ReadAvailableMedusaPacketsAsync(
                fixture.Hit.Socket);
            Check.True(
                setupInvoked &&
                fixture.Hit.Socket.Session.IsDisconnected &&
                gateWasFree &&
                !MedusaHasPendingCast(fixture.Handler) &&
                packets.All(packet =>
                    MedusaPacketOpcode(packet) !=
                        Opcodes.SkillCastInterrupt),
                "an expiry setup fault after initial status admission exact-fails-closed after the status gate and releases the prepared cast");
        }
        finally
        {
            MedusaExpirySetupHook.SetValue(
                fixture.Hit.Registry,
                null);
            ExactStatusDisconnectHook.SetValue(
                fixture.Hit.Registry,
                null);
        }
    }
#endif
}
