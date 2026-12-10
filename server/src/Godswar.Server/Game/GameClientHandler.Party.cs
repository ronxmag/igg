using Godswar.Server.Protocol;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private async Task<bool> TryHandlePartyPacketAsync(
        GamePacket packet,
        CancellationToken cancellationToken)
    {
        if (packet.Opcode == Opcodes.RepetitionResponse)
        {
            await HandleMedusaInvitationResponseAsync(
                packet,
                cancellationToken);
            return true;
        }
        if (packet.Opcode == Opcodes.RepetitionLeave)
        {
            await HandleMedusaLeaderEndAsync(packet, cancellationToken);
            return true;
        }
        if (packet.Opcode == Opcodes.RepetitionPanelAction)
        {
            await HandleMedusaLeaderPanelActionAsync(
                packet,
                cancellationToken);
            return true;
        }
        if (!PartyProtocol.IsClientAction(packet.Opcode))
        {
            return false;
        }
        if (!PartyProtocol.TryReadAction(packet, out var action))
        {
            Console.Error.WriteLine(
                $"[party] rejected malformed opcode={packet.Opcode}");
            return true;
        }

        var canceledInvitation =
            _registry.CancelMedusaInvitationForSession(_session);
        if (canceledInvitation is not null)
        {
            await PublishMedusaInvitationResetAsync(
                canceledInvitation,
                cancellationToken);
        }

        var now = DateTimeOffset.UtcNow;
        var result = packet.Opcode switch
        {
            Opcodes.PartyInvite => _registry.InvitePartyMember(
                _session,
                action.FirstName,
                action.SecondName,
                now),
            Opcodes.PartyAccept => _registry.AcceptPartyInvite(
                _session,
                action.FirstName,
                action.SecondName,
                now),
            Opcodes.PartyRemove => _registry.RemovePartyMember(
                _session,
                action.FirstName,
                action.SecondName),
            Opcodes.PartyChangeLeader => _registry.ChangePartyLeader(
                _session,
                action.FirstName,
                action.SecondName),
            Opcodes.PartyDissolve => _registry.DissolveParty(
                _session,
                action.FirstName),
            Opcodes.PartyLeave => _registry.LeaveParty(
                _session,
                action.FirstName),
            Opcodes.PartyReject => _registry.RejectPartyInvite(
                _session,
                action.FirstName,
                action.SecondName,
                now),
            _ => throw new InvalidOperationException(
                "Unsupported party action.")
        };

        if (result.Status != PartyOperationStatus.Applied)
        {
            Console.WriteLine(
                $"[party] rejected opcode={packet.Opcode} " +
                $"status={result.Status}");
            // O27: a refused invite/accept may carry one game-log line telling
            // the actor why (offline, already in a party, full, expired).
            await PublishPartyDeliveriesAsync(
                result.Deliveries,
                cancellationToken);
            return true;
        }

        await PublishPartyDeliveriesAsync(
            result.Deliveries,
            cancellationToken);
        if (result.Invitation is not null)
        {
            _ = ExpirePartyInvitationAfterLifetimeAsync(result.Invitation);
        }
        // Joining a party no longer offers 美杜莎之岛 entry. The operator's rule is
        // that being in a party is not being invited into the run: a member who
        // should come in is named from inside the instance (the 10224 invitation
        // this same handler serves), and a party member who merely accepted an
        // invitation keeps his own daily attempt and stays outside.
        return true;
    }

    /// <summary>
    /// O27: when the invitee neither accepts nor refuses in time, tell the
    /// inviter once. The registry ignores the timer if the invitation was
    /// answered, withdrawn by a logout, or replaced by a newer invite.
    /// </summary>
    private async Task ExpirePartyInvitationAfterLifetimeAsync(
        PartyInvitationTicket invitation)
    {
        try
        {
            var delay = invitation.ExpiresAt - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, CancellationToken.None);
            }
            var notice = _registry.ExpirePartyInvitation(
                invitation,
                DateTimeOffset.UtcNow);
            if (notice is not null)
            {
                await PublishPartyDeliveriesAsync(
                    [notice],
                    CancellationToken.None);
                Console.WriteLine(
                    "[party] invitation unanswered " +
                    $"inviter={invitation.InviterCharacterId} " +
                    $"target={invitation.TargetCharacterId}");
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(
                $"[party] invitation timeout failed: {error.Message}");
        }
    }

    private async Task LeavePartyForSessionExitAsync()
    {
        try
        {
            var canceledInvitation =
                _registry.CancelMedusaInvitationForSession(_session);
            if (canceledInvitation is not null)
            {
                await PublishMedusaInvitationResetAsync(
                    canceledInvitation,
                    CancellationToken.None);
            }
            var result = _registry.RemovePartySession(_session);
            await PublishPartyDeliveriesAsync(
                result.Deliveries,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"[party] failed session-exit cleanup: {ex.Message}");
        }
    }

    private static async Task PublishPartyDeliveriesAsync(
        IReadOnlyList<PartyDelivery> deliveries,
        CancellationToken cancellationToken)
    {
        foreach (var delivery in deliveries)
        {
            try
            {
                await delivery.Recipient.SendAsync(
                    delivery.Packet,
                    cancellationToken,
                    delivery.Label);
            }
            catch (Exception ex) when (
                ex is not OperationCanceledException ||
                !cancellationToken.IsCancellationRequested)
            {
                Console.WriteLine(
                    $"[party] failed {delivery.Label}: {ex.Message}");
            }
        }
    }
}
