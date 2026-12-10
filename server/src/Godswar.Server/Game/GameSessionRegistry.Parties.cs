using Godswar.Server.Networking;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;

namespace Godswar.Server.Game;

internal sealed partial class GameSessionRegistry
{
    // PARTY-INVITE pi1 (the admin 6 Dec, o1): two minutes to answer (was one). The stock client only shows a blinking
    // envelope under the minimap for an invite, so the invitee also gets a game-log line pointing at it.
    private static readonly TimeSpan PartyInvitationLifetime =
        TimeSpan.FromMinutes(2);
    private readonly Dictionary<int, PartyState> _partiesByCharacter = [];
    private readonly Dictionary<PartyInvitationKey, DateTimeOffset>
        _partyInvitations = [];
    private long _nextPartyId;

    internal PartyOperationResult InvitePartyMember(
        ClientSession actorSession,
        string actorName,
        string targetName,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            PrunePartyInvitationsLocked(now);
            if (!TryGetPartyActorLocked(
                    actorSession,
                    actorName,
                    out var actor,
                    out var status))
            {
                return PartyOperationResult.Rejected(status);
            }

            if (!TryFindOnlinePartyMemberLocked(
                    targetName,
                    actor.RealmId,
                    out var target))
            {
                // O27: the inviter used to hear nothing when the name was offline.
                return PartyOperationResult.Rejected(
                    PartyOperationStatus.TargetUnavailable,
                    PartyNotice(
                        actorSession,
                        PartyNoticeText(
                            targetName,
                            "{0} is not online or cannot be reached.",
                            "That player is not online or cannot be reached."),
                        "PartyInviteUnavailable"));
            }
            if (target.CharacterId == actor.CharacterId)
            {
                return PartyOperationResult.Rejected(
                    PartyOperationStatus.InvalidTarget);
            }
            if (_partiesByCharacter.ContainsKey(target.CharacterId))
            {
                return PartyOperationResult.Rejected(
                    PartyOperationStatus.AlreadyInParty,
                    PartyNotice(
                        actorSession,
                        PartyNoticeText(
                            target.CharacterName,
                            "{0} is already in a party.",
                            "That player is already in a party."),
                        "PartyInviteAlreadyInParty"));
            }

            if (_partiesByCharacter.TryGetValue(
                    actor.CharacterId,
                    out var party))
            {
                NormalizePartyLocked(party);
                if (!_partiesByCharacter.TryGetValue(
                        actor.CharacterId,
                        out party))
                {
                    party = null;
                }
                else if (party.MemberCharacterIds[0] != actor.CharacterId)
                {
                    return PartyOperationResult.Rejected(
                        PartyOperationStatus.NotLeader,
                        PartyNotice(
                            actorSession,
                            "Only the party leader can invite players.",
                            "PartyInviteNotLeader"));
                }
                else if (party.MemberCharacterIds.Count >=
                         PartyProtocol.MaximumMembers)
                {
                    return PartyOperationResult.Rejected(
                        PartyOperationStatus.PartyFull,
                        PartyNotice(
                            actorSession,
                            "Your party is full.",
                            "PartyInviteFull"));
                }
            }

            var expiresAt = now + PartyInvitationLifetime;
            _partyInvitations[new PartyInvitationKey(
                actor.CharacterId,
                target.CharacterId)] = expiresAt;
            return Applied(
                new PartyDelivery(
                    target.Session,
                    PacketBuilder.PartyAction(
                        Opcodes.PartyInvite,
                        actor.ObjectId,
                        actor.CharacterName,
                        target.CharacterName),
                    "PartyInvite"),
                PartyNotice(
                    target.Session,
                    PartyInviteReceivedText(actor.CharacterName),
                    "PartyInviteEnvelopeHint")) with // PARTY-INVITE pi1
            {
                Invitation = new PartyInvitationTicket(
                    actor.CharacterId,
                    target.CharacterId,
                    target.CharacterName,
                    expiresAt)
            };
        }
    }

    internal PartyOperationResult AcceptPartyInvite(
        ClientSession actorSession,
        string inviterName,
        string actorName,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            PrunePartyInvitationsLocked(now);
            if (!TryGetPartyActorLocked(
                    actorSession,
                    actorName,
                    out var actor,
                    out var status))
            {
                return PartyOperationResult.Rejected(status);
            }
            if (_partiesByCharacter.ContainsKey(actor.CharacterId))
            {
                return PartyOperationResult.Rejected(
                    PartyOperationStatus.AlreadyInParty);
            }
            if (!TryFindOnlinePartyMemberLocked(
                    inviterName,
                    actor.RealmId,
                    out var inviter))
            {
                return PartyOperationResult.Rejected(
                    PartyOperationStatus.TargetUnavailable,
                    PartyNotice(
                        actorSession,
                        PartyNoticeText(
                            inviterName,
                            "{0} is no longer online.",
                            "The inviting player is no longer online."),
                        "PartyAcceptInviterGone"));
            }

            var invitationKey = new PartyInvitationKey(
                inviter.CharacterId,
                actor.CharacterId);
            // O27: an invitation past its deadline is left for the timeout to
            // remove, so the inviter still gets the "did not answer" line.
            if (!TryTakeLivePartyInvitationLocked(invitationKey, now))
            {
                return PartyOperationResult.Rejected(
                    PartyOperationStatus.InvitationMissing,
                    PartyNotice(
                        actorSession,
                        "The party invitation has expired.",
                        "PartyAcceptExpired"));
            }

            PartyState party;
            if (_partiesByCharacter.TryGetValue(
                    inviter.CharacterId,
                    out var existingParty))
            {
                NormalizePartyLocked(existingParty);
                if (!_partiesByCharacter.TryGetValue(
                        inviter.CharacterId,
                        out party!))
                {
                    return PartyOperationResult.Rejected(
                        PartyOperationStatus.InvitationMissing);
                }
                if (party.MemberCharacterIds[0] != inviter.CharacterId)
                {
                    return PartyOperationResult.Rejected(
                        PartyOperationStatus.NotLeader);
                }
                if (party.MemberCharacterIds.Count >=
                    PartyProtocol.MaximumMembers)
                {
                    return PartyOperationResult.Rejected(
                        PartyOperationStatus.PartyFull,
                        PartyNotice(
                            actorSession,
                            "That party is full.",
                            "PartyAcceptFull"));
                }
            }
            else
            {
                party = new PartyState(
                    checked(++_nextPartyId),
                    [inviter.CharacterId]);
                _partiesByCharacter.Add(inviter.CharacterId, party);
            }

            party.MemberCharacterIds.Add(actor.CharacterId);
            _partiesByCharacter.Add(actor.CharacterId, party);
            RemovePartyInvitationsForLocked(actor.CharacterId);
            return Applied(BuildPartyRefreshDeliveriesLocked(party));
        }
    }

    internal PartyOperationResult RejectPartyInvite(
        ClientSession actorSession,
        string inviterName,
        string actorName,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            PrunePartyInvitationsLocked(now);
            if (!TryGetPartyActorLocked(
                    actorSession,
                    actorName,
                    out var actor,
                    out var status))
            {
                return PartyOperationResult.Rejected(status);
            }
            if (!TryFindOnlinePartyMemberLocked(
                    inviterName,
                    actor.RealmId,
                    out var inviter) ||
                !TryTakeLivePartyInvitationLocked(
                    new PartyInvitationKey(
                        inviter.CharacterId,
                        actor.CharacterId),
                    now))
            {
                return PartyOperationResult.Rejected(
                    PartyOperationStatus.InvitationMissing);
            }

            // PARTY (r02): tell the inviter. The client has no handler for a
            // forwarded 10132 and the 10131 tip layout is unproven, so this is
            // one line in the stock personal game log (no dialog).
            return Applied(
                new PartyDelivery(
                    inviter.Session,
                    PacketBuilder.PersonalGameLog(
                        PartyInviteDeclinedText(actor.CharacterName)),
                    "PartyInviteDeclined"));
        }
    }

    internal static string PartyInviteDeclinedText(string declinerName) =>
        PartyNoticeText(
            declinerName,
            "{0} declined your party invitation.",
            "Your party invitation was declined.");

    // PARTY-INVITE pi1: the invitee's hint; the invite frame itself only lights the envelope.
    internal static string PartyInviteReceivedText(string inviterName) =>
        PartyNoticeText(
            inviterName,
            "{0} invited you to a party: click the blinking envelope under the minimap to answer (2 minutes).",
            "You were invited to a party: click the blinking envelope under the minimap to answer (2 minutes).");

    internal static string PartyInviteUnansweredText(string targetName) =>
        PartyNoticeText(
            targetName,
            "{0} did not answer your party invitation.",
            "Your party invitation was not answered.");

    /// <summary>
    /// O27: the invitee neither accepted nor refused before the invitation
    /// lifetime ran out. Only the timer armed by the invite removes an expired
    /// entry, and only when it is still the same invitation (a re-invite
    /// replaces the deadline), so the inviter gets exactly one line.
    /// </summary>
    internal PartyDelivery? ExpirePartyInvitation(
        PartyInvitationTicket ticket,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        lock (_gate)
        {
            var key = new PartyInvitationKey(
                ticket.InviterCharacterId,
                ticket.TargetCharacterId);
            if (!_partyInvitations.TryGetValue(key, out var expiresAt) ||
                expiresAt != ticket.ExpiresAt ||
                expiresAt > now)
            {
                return null;
            }

            _partyInvitations.Remove(key);
            if (!TryFindOnlinePartyMemberByIdLocked(
                    ticket.InviterCharacterId,
                    out var inviter))
            {
                return null;
            }

            return new PartyDelivery(
                inviter.Session,
                PacketBuilder.PersonalGameLog(
                    PartyInviteUnansweredText(ticket.TargetName)),
                "PartyInviteUnanswered");
        }
    }

    private bool TryTakeLivePartyInvitationLocked(
        PartyInvitationKey key,
        DateTimeOffset now) =>
        _partyInvitations.TryGetValue(key, out var expiresAt) &&
        expiresAt > now &&
        _partyInvitations.Remove(key);

    /// <summary>
    /// O27: names come from the client frame, so only a short printable-ASCII
    /// name is quoted; anything else gets the generic wording (the personal
    /// game log refuses non-printable text).
    /// </summary>
    internal static string PartyNoticeText(
        string? name,
        string withName,
        string generic)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        return trimmed.Length is > 0 and <= 32 &&
               trimmed.All(static character => character is >= ' ' and <= '~')
            ? string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                withName,
                trimmed)
            : generic;
    }

    private static PartyDelivery PartyNotice(
        ClientSession recipient,
        string text,
        string label) =>
        new(recipient, PacketBuilder.PersonalGameLog(text), label);

    internal PartyOperationResult RemovePartyMember(
        ClientSession actorSession,
        string actorName,
        string targetName)
    {
        lock (_gate)
        {
            if (!TryGetPartyActorLocked(
                    actorSession,
                    actorName,
                    out var actor,
                    out var status))
            {
                return PartyOperationResult.Rejected(status);
            }
            if (!TryGetLedPartyLocked(actor, out var party, out status))
            {
                return PartyOperationResult.Rejected(status);
            }
            if (!TryFindPartyMemberLocked(
                    party,
                    targetName,
                    out var target) ||
                target.CharacterId == actor.CharacterId)
            {
                return PartyOperationResult.Rejected(
                    PartyOperationStatus.InvalidTarget);
            }

            return RemoveMemberLocked(
                party,
                target,
                notifyRemovedMember: true);
        }
    }

    internal PartyOperationResult ChangePartyLeader(
        ClientSession actorSession,
        string actorName,
        string targetName)
    {
        lock (_gate)
        {
            if (!TryGetPartyActorLocked(
                    actorSession,
                    actorName,
                    out var actor,
                    out var status))
            {
                return PartyOperationResult.Rejected(status);
            }
            if (!TryGetLedPartyLocked(actor, out var party, out status))
            {
                return PartyOperationResult.Rejected(status);
            }
            if (!TryFindPartyMemberLocked(
                    party,
                    targetName,
                    out var target) ||
                target.CharacterId == actor.CharacterId)
            {
                return PartyOperationResult.Rejected(
                    PartyOperationStatus.InvalidTarget);
            }

            party.MemberCharacterIds.Remove(target.CharacterId);
            party.MemberCharacterIds.Insert(0, target.CharacterId);
            return Applied(BuildPartyRefreshDeliveriesLocked(party));
        }
    }

    internal PartyOperationResult DissolveParty(
        ClientSession actorSession,
        string actorName)
    {
        lock (_gate)
        {
            if (!TryGetPartyActorLocked(
                    actorSession,
                    actorName,
                    out var actor,
                    out var status))
            {
                return PartyOperationResult.Rejected(status);
            }
            if (!TryGetLedPartyLocked(actor, out var party, out status))
            {
                return PartyOperationResult.Rejected(status);
            }

            var deliveries = BuildPartyResetDeliveriesLocked(
                party,
                Opcodes.PartyDestroy,
                actor);
            RemovePartyLocked(party);
            return Applied(deliveries);
        }
    }

    internal PartyOperationResult LeaveParty(
        ClientSession actorSession,
        string actorName)
    {
        lock (_gate)
        {
            if (!TryGetPartyActorLocked(
                    actorSession,
                    actorName,
                    out var actor,
                    out var status))
            {
                return PartyOperationResult.Rejected(status);
            }
            if (!_partiesByCharacter.TryGetValue(
                    actor.CharacterId,
                    out var party))
            {
                return PartyOperationResult.Rejected(
                    PartyOperationStatus.InvalidTarget);
            }

            return RemoveMemberLocked(
                party,
                actor,
                notifyRemovedMember: true);
        }
    }

    internal PartyOperationResult RemovePartySession(
        ClientSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session, out var context) ||
                !_partiesByCharacter.TryGetValue(
                    context.CharacterId,
                    out var party))
            {
                return Applied();
            }

            return RemoveMemberLocked(
                party,
                context,
                notifyRemovedMember: false);
        }
    }

    internal bool CanInitiateInstance(ClientSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session, out var actor))
            {
                return false;
            }
            if (!_partiesByCharacter.TryGetValue(
                    actor.CharacterId,
                    out var party))
            {
                return true;
            }

            NormalizePartyLocked(party);
            return !_partiesByCharacter.TryGetValue(
                       actor.CharacterId,
                       out party) ||
                   party.MemberCharacterIds[0] == actor.CharacterId;
        }
    }

    internal PartyMembershipSnapshot? GetPartyMembership(
        ClientSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session, out var actor) ||
                !_partiesByCharacter.TryGetValue(
                    actor.CharacterId,
                    out var party))
            {
                return null;
            }

            NormalizePartyLocked(party);
            return _partiesByCharacter.TryGetValue(
                actor.CharacterId,
                out party)
                ? new PartyMembershipSnapshot(
                    party.Id,
                    party.MemberCharacterIds[0] == actor.CharacterId,
                    party.MemberCharacterIds.ToArray())
                : null;
        }
    }

    private sealed class PartyState(
        long id,
        List<int> memberCharacterIds)
    {
        public long Id { get; } = id;

        public List<int> MemberCharacterIds { get; } =
            memberCharacterIds;
    }

    private readonly record struct PartyInvitationKey(
        int InviterCharacterId,
        int TargetCharacterId);
}
