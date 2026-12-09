using System.Security.Cryptography;
using System.Text;
using Godswar.Server.Domain.World.Instances;

namespace Godswar.Server.Application.WorldInstances;

internal readonly record struct AtlantisCompletionMember(int AccountId, int CharacterId);

/// <summary>
/// ATLANTIS-POINTS (W64, the admin hn1b o2): the balance a settled Atlantis run pays. Honor is
/// <c>character_base.medusa_honor_points</c> (the Character window's Honor row); Point is
/// <c>character_base.exchange_point</c> (the window's "Point" row, spent at the Point Exchanger), which is
/// what retail called Hard Points. The value is fixed when the request is built, so a parked retry pays the
/// same balance even if the switch changes in between.
/// </summary>
internal enum AtlantisRewardCurrency : byte
{
    Honor = 0,
    Point = 1
}

internal readonly record struct AtlantisCompletionRewardAward(int HardPoints, uint TitleId, string TitleName,
    AtlantisRewardCurrency Currency = AtlantisRewardCurrency.Honor)
{
    /// <summary>The <c>currency</c> column value of the settlement and member rows.</summary>
    public string CurrencyCode => AtlantisCompletionRewardPolicy.CurrencyCode(Currency);
}

internal static class AtlantisCompletionRewardPolicy
{
    public const string Revision = "atlantis-completion-v2";
    public const int CompletedHardPoints = 2800;

    /// <summary>Team points that complete the run.</summary>
    public const int CompletionTeamPoints = 850;

    public const uint SeabedExplorerTitleId = 5013;
    public const uint DeepSeaHunterTitleId = 5014;

    /// <summary>
    /// ATLANTIS-POINTS (W64): 1 = runs pay Points (exchange_point) at the retail table (x1); 0 = Honor, scaled
    /// by instance.atlantis_hardpoints, as before.
    /// </summary>
    public const string PaysPointsKey = "atlantis.pays_points";

    public static bool PaysPoints =>
        Godswar.Server.Application.Rates.ServerRates.Current.Absolute(PaysPointsKey) == 1;

    public static string CurrencyCode(AtlantisRewardCurrency currency) => currency switch
    {
        AtlantisRewardCurrency.Honor => "honor",
        AtlantisRewardCurrency.Point => "exchange_point",
        _ => throw new ArgumentOutOfRangeException(nameof(currency))
    };

    /// <summary>
    /// Team points to HardPoints for a run that ends before completion.
    /// </summary>
    /// <remarks>
    /// Published operator table. A tier is earned by reaching its score, so a
    /// score between tiers takes the highest tier at or below it ("floor"): 63
    /// points pay the 50 tier, 720 pay the 700 tier.
    /// </remarks>
    private static readonly (int Score, int HardPoints)[] IncompleteTiers =
    [
        (0, 200),
        (50, 600),
        (80, 900),
        (100, 1_000),
        (150, 1_200),
        (180, 1_300),
        (220, 1_420),
        (250, 1_540),
        (350, 1_660),
        (400, 1_820),
        (500, 2_000),
        (600, 2_200),
        (700, 2_400)
    ];

    /// <summary>
    /// The award an ending run earned: the completed party award at the
    /// completion threshold, otherwise the highest incomplete tier at or below
    /// the team points, with no title.
    /// </summary>
    public static AtlantisCompletionRewardAward Resolve(
        int teamPoints,
        int admittedMemberCount)
    {
        // ATLANTIS-POINTS (W64): read once here, so the currency is part of the award and the request hash.
        var currency = PaysPoints ? AtlantisRewardCurrency.Point : AtlantisRewardCurrency.Honor;
        if (teamPoints >= CompletionTeamPoints)
        {
            return admittedMemberCount switch
            {
                1 => new(Scaled(CompletedHardPoints, currency), DeepSeaHunterTitleId, "Deep Sea Hunter", currency),
                >= 2 and <= 5 => new(Scaled(CompletedHardPoints, currency), SeabedExplorerTitleId, "Seabed Explorer",
                    currency),
                _ => throw new ArgumentOutOfRangeException(nameof(admittedMemberCount))
            };
        }

        var hardPoints = IncompleteTiers[0].HardPoints;
        foreach (var tier in IncompleteTiers)
        {
            if (teamPoints < tier.Score)
            {
                break;
            }
            hardPoints = tier.HardPoints;
        }
        return new(Scaled(hardPoints, currency), 0, string.Empty, currency);
    }

    // RATES: Atlantis honour multiplier (public.server_rates). A multiplier of
    // 0 still pays 1, because a settled run must credit a positive amount.
    // ATLANTIS-POINTS (W64): Points are paid at the retail table, x1; the multiplier applies to Honor only.
    private static int Scaled(int hardPoints, AtlantisRewardCurrency currency) =>
        currency == AtlantisRewardCurrency.Point ? hardPoints : Math.Max(
            1,
            Godswar.Server.Application.Rates.ServerRates.Current.Multiply(
                Godswar.Server.Application.Rates.ServerRateKeys.AtlantisHardPoints,
                hardPoints,
                100_000_000));
}

/// <summary>
/// Evidence captured from the completed original instance. The durable entry
/// reservation fences the admitted roster; current connection ownership only
/// controls projection, never entitlement to an already earned reward.
/// </summary>
internal sealed class AtlantisCompletionRewardRequest
{
    public AtlantisCompletionRewardRequest(WorldInstanceId worldInstanceId, RealmId realmId,
        Guid admissionReservationId, DateTimeOffset startedAtUtc, DateTimeOffset completedAtUtc,
        int finalScore, IReadOnlyCollection<AtlantisCompletionMember> admittedMembers,
        IReadOnlyCollection<AtlantisCompletionMember> frozenMembers,
        IReadOnlyCollection<Guid>? admissionReservationIds = null)
    {
        ArgumentNullException.ThrowIfNull(admittedMembers);
        ArgumentNullException.ThrowIfNull(frozenMembers);
        var reservations = (admissionReservationIds ?? [admissionReservationId])
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Order()
            .ToArray();
        var admitted = admittedMembers.OrderBy(member => member.CharacterId).ToArray();
        var members = frozenMembers.OrderBy(member => member.CharacterId).ToArray();
        if (!worldInstanceId.IsValid || !realmId.IsValid || admissionReservationId == Guid.Empty ||
            reservations.Length == 0 || !reservations.Contains(admissionReservationId) ||
            startedAtUtc == default || startedAtUtc.Offset != TimeSpan.Zero || completedAtUtc.Offset != TimeSpan.Zero ||
            completedAtUtc < startedAtUtc ||
            // A run that reaches its own forty-minute deadline terminalizes exactly
            // on it, so the bound is inclusive: only a run that outlived its limit
            // is invalid evidence.
            completedAtUtc - startedAtUtc > TimeSpan.FromMinutes(40) ||
            finalScore is < 0 or > AtlantisCompletionRewardPolicy.CompletionTeamPoints ||
            !IsValidRoster(admitted) || !IsValidRoster(members))
        {
            throw new ArgumentException("Invalid authoritative Atlantis completion evidence.");
        }
        WorldInstanceId = worldInstanceId;
        RealmId = realmId;
        AdmissionReservationId = admissionReservationId;
        AdmissionReservationIds = Array.AsReadOnly(reservations);
        StartedAtUtc = startedAtUtc;
        CompletedAtUtc = completedAtUtc;
        FinalScore = finalScore;
        AdmittedMembers = Array.AsReadOnly(admitted);
        AdmittedCharacterIds = Array.AsReadOnly(admitted.Select(member => member.CharacterId).ToArray());
        FrozenMembers = Array.AsReadOnly(members);
        CharacterIds = Array.AsReadOnly(members.Select(member => member.CharacterId).ToArray());
        // RECONNECT: admitted but not inside at the end = forfeited (never paid, never blocks the others).
        ForfeitedCharacterIds = Array.AsReadOnly(AdmittedCharacterIds.Except(CharacterIds).Order().ToArray());
        Award = AtlantisCompletionRewardPolicy.Resolve(finalScore, admitted.Length);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(AtlantisCompletionRewardPolicy.Revision);
            writer.Write(worldInstanceId.Value.ToByteArray());
            writer.Write(realmId.Value);
            writer.Write(admissionReservationId.ToByteArray());
            writer.Write(startedAtUtc.UtcTicks);
            writer.Write(completedAtUtc.UtcTicks);
            writer.Write(finalScore);
            writer.Write(Award.HardPoints);
            writer.Write(Award.TitleId);
            writer.Write(admitted.Length);
            foreach (var member in admitted)
            {
                writer.Write(member.AccountId);
                writer.Write(member.CharacterId);
            }
            writer.Write(members.Length);
            foreach (var member in members)
            {
                writer.Write(member.AccountId);
                writer.Write(member.CharacterId);
            }
            writer.Write(reservations.Length);
            foreach (var reservation in reservations)
            {
                writer.Write(reservation.ToByteArray());
            }
            // ATLANTIS-POINTS (W64): only a Point settlement adds a marker, so every Honor request keeps the hash
            // it had before (existing rows still replay as Duplicate), and an Honor and a Point request for the
            // same run can never share a hash.
            if (Award.Currency == AtlantisRewardCurrency.Point)
            {
                writer.Write("currency:exchange_point");
            }
        }
        RequestHash = Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    public WorldInstanceId WorldInstanceId { get; }
    public RealmId RealmId { get; }
    public Guid AdmissionReservationId { get; }

    /// <summary>
    /// Every admission reservation that put a member into this run: the leader's
    /// own and, for a member who confirmed the party window after the run was
    /// sealed, that member's own. The ledger check reads them as a set.
    /// </summary>
    public IReadOnlyList<Guid> AdmissionReservationIds { get; }
    public DateTimeOffset StartedAtUtc { get; }
    public DateTimeOffset CompletedAtUtc { get; }
    public TimeSpan Elapsed => CompletedAtUtc - StartedAtUtc;
    public int FinalScore { get; }
    public IReadOnlyList<AtlantisCompletionMember> AdmittedMembers { get; }
    public IReadOnlyList<int> AdmittedCharacterIds { get; }
    public IReadOnlyList<AtlantisCompletionMember> FrozenMembers { get; }
    public IReadOnlyList<int> CharacterIds { get; }
    public IReadOnlyList<int> ForfeitedCharacterIds { get; }
    public AtlantisCompletionRewardAward Award { get; }
    public string RequestHash { get; }

    private static bool IsValidRoster(AtlantisCompletionMember[] members) =>
        members.Length is >= 1 and <= 5 &&
        members.All(member => member.AccountId > 0 && member.CharacterId > 0) &&
        // MULTILOGIN-POLICY ml1: distinct characters only (admission, gated by account.multi_login, decides accounts;
        // a run admitted with the switch on must still settle after it is turned off).
        members.Select(member => member.CharacterId).Distinct().Count() == members.Length;
}

internal enum AtlantisCompletionRewardStatus : byte
{
    Applied = 1,
    Duplicate = 2,
    RequestConflict = 3,
    AdmissionConflict = 4,
    CharacterUnavailable = 5
}

/// <summary>
/// One paid member. <see cref="BalanceBefore"/> / <see cref="BalanceAfter"/> are the balance the award paid
/// into (<see cref="Currency"/>): Honor or Point. The DB columns keep their old names honor_before / honor_after
/// so an older dll still reads and writes them (ATLANTIS-POINTS, W64).
/// </summary>
internal readonly record struct AtlantisCompletionRewardMember(int AccountId, int CharacterId,
    byte Camp, int BalanceBefore, int BalanceAfter, long RewardRevision, uint AwardedTitleId,
    AtlantisRewardCurrency Currency = AtlantisRewardCurrency.Honor);

internal sealed record AtlantisCompletionRewardReceipt(AtlantisCompletionRewardStatus Status,
    WorldInstanceId WorldInstanceId, AtlantisCompletionRewardAward Award,
    IReadOnlyList<AtlantisCompletionRewardMember> Members)
{
    public bool Succeeded => Status is AtlantisCompletionRewardStatus.Applied or AtlantisCompletionRewardStatus.Duplicate;
}

internal interface IAtlantisCompletionRewardStore
{
    Task<AtlantisCompletionRewardReceipt> SettleAsync(AtlantisCompletionRewardRequest request,
        CancellationToken cancellationToken = default);
}
