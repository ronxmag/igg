using Godswar.Server.Networking;

namespace Godswar.Server.Game;

internal enum PartyOperationStatus : byte
{
    Applied = 0,
    ActorUnavailable = 1,
    InvalidActorName = 2,
    TargetUnavailable = 3,
    InvalidTarget = 4,
    NotLeader = 5,
    AlreadyInParty = 6,
    PartyFull = 7,
    InvitationMissing = 8
}

internal sealed record PartyDelivery(
    ClientSession Recipient,
    byte[] Packet,
    string Label);

internal sealed record PartyOperationResult(
    PartyOperationStatus Status,
    IReadOnlyList<PartyDelivery> Deliveries)
{
    /// <summary>O27: set on an applied invitation so the handler can time it out.</summary>
    public PartyInvitationTicket? Invitation { get; init; }

    public static PartyOperationResult Rejected(
        PartyOperationStatus status) => new(status, []);

    /// <summary>O27: a refused operation that still tells the actor why (one game-log line).</summary>
    public static PartyOperationResult Rejected(
        PartyOperationStatus status,
        PartyDelivery? notice) =>
        new(status, notice is null ? [] : [notice]);
}

/// <summary>O27: one pending party invitation, as armed by the invite that created it.</summary>
internal sealed record PartyInvitationTicket(
    int InviterCharacterId,
    int TargetCharacterId,
    string TargetName,
    DateTimeOffset ExpiresAt);

internal sealed record PartyMembershipSnapshot(
    long PartyId,
    bool IsLeader,
    IReadOnlyList<int> MemberCharacterIds);

internal readonly record struct PartyMemberSnapshot(
    int CharacterId,
    uint ObjectId,
    int CurrentHp,
    int MaxHp,
    int Level,
    byte Profession,
    string Name,
    short MapId,
    float PositionX,
    float PositionZ);
