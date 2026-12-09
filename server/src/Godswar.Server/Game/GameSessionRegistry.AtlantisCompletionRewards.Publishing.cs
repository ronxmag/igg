using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Networking;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

internal sealed partial class GameSessionRegistry
{
    private async Task PublishAtlantisCompletionRewardsAsync(AtlantisCompletionEvidence evidence,
        AtlantisCompletionRewardReceipt receipt, CancellationToken cancellationToken)
    {
        var request = evidence.Request ?? throw new InvalidOperationException("Missing completion award evidence.");
        foreach (var reward in receipt.Members)
        {
            Task? completion = null;
            ClientSession? recipient = null;
            lock (_gate)
            {
                // A finisher may already have teleported. The current account
                // and character lease governs projection, not the old map.
                var current = _sessions.Values.FirstOrDefault(context =>
                    context.AccountId == reward.AccountId && context.CharacterId == reward.CharacterId &&
                    context.WorldReady && IsCurrentAccountSession(context.AccountId,
                        context.Session, context.Ownership));
                if (current is null) continue;
                var character = current.Character;
                var paysPoints = reward.Currency == AtlantisRewardCurrency.Point; // ATLANTIS-POINTS (W64)
                if (paysPoints)
                {
                    // ATLANTIS-POINTS (W64): Point is not fenced by medusa_reward_revision (title selection, Medusa and
                    // the Battlefield Awarder move that revision without touching Point). Project the credit when the
                    // session still holds the balance it was settled on; any other value was already re-read from the
                    // database after the commit (voucher, shop), so it includes this credit.
                    if (character.ExchangePoint == reward.BalanceBefore) character.ExchangePoint = reward.BalanceAfter;
                    if (character.MedusaRewardRevision <= reward.RewardRevision)
                        character.MedusaRewardRevision = reward.RewardRevision;
                }
                else if (character.MedusaRewardRevision <= reward.RewardRevision)
                {
                    character.MedusaHonorPoints = reward.BalanceAfter;
                    character.MedusaRewardRevision = reward.RewardRevision;
                }
                // Only a completed run grants a title; an incomplete settlement
                // pays HardPoints alone.
                if (reward.AwardedTitleId != 0)
                {
                    character.AddOwnedTitle(reward.AwardedTitleId);
                }
                recipient = current.Session;
                var packets = new ReadOnlyMemory<byte>[]
                {
                    PacketBuilder.MedusaDesignationInfo(character),
                    // ATLANTIS-POINTS (W64): Points print "Obtain N Point" (wire 96); the client adds that to its Honor
                    // field, so the PlayerDetail right after it must stay last: it sets Honor (124) and Point (128).
                    PacketBuilder.RepetitionReward(receipt.Award.HardPoints, paysPoints
                        ? PacketBuilder.RepetitionRewardHardPointOffset
                        : PacketBuilder.RepetitionRewardSimplePointOffset),
                    PacketBuilder.PlayerDetail(character)
                };
                // Stage 4 audit: 3 packets, state-bearing (title list, HardPoints, player detail), always smaller than
                // the 128-packet queue; a rejection means the client is stuck, so the designed disconnect is kept.
                if (!recipient.TryAdmitExactBatch(packets, out completion)) recipient.Disconnect();
            }
            if (completion is not null && recipient is not null)
                await ObserveAtlantisRewardWriteAsync(recipient, completion);
        }

        var leaderId = _atlantisLeaderCharacterIds.GetValueOrDefault(receipt.WorldInstanceId);
        var name = evidence.Members.FirstOrDefault(member => member.CharacterId == leaderId)?.Name ??
            evidence.Members[0].Name;
        var solo = request.AdmittedMembers.Count == 1;
        var subject = new string(name.Take(32).Select(character => character <= 127 ? character : '?').ToArray());
        // A completed run keeps its original wording; a run that ended before the
        // completion threshold announces the tier it actually earned, with no
        // title.
        var announcement = receipt.Award.TitleId == 0
            ? solo
                ? $"{subject} left Atlantis with +{receipt.Award.HardPoints} HardPoints."
                : $"{subject}'s party left Atlantis with +{receipt.Award.HardPoints} HardPoints each."
            : solo
                // RATES: the amount follows the award (multiplier), not a fixed 2,800.
                ? $"{subject} cleared Atlantis solo! +{receipt.Award.HardPoints.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} HardPoints and the title Deep Sea Hunter."
                : $"{subject}'s party cleared Atlantis! +{receipt.Award.HardPoints.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} HardPoints each and the title Seabed Explorer.";
        if (Godswar.Server.Application.SystemAlerts.SystemAlerts.TryOverride(
                Godswar.Server.Application.SystemAlerts.SystemAlertIds.AtlantisClear, out var alert)) // IG2: the admin's row
        {
            GameSessionContext[] targets;
            lock (_gate)
                targets = _sessions.Values.Where(context => context.WorldReady && context.RealmId == request.RealmId &&
                    IsCurrentAccountSession(context.AccountId, context.Session, context.Ownership)).ToArray();
            await DeliverSystemAlertAsync(alert, targets, _ => announcement, "AtlantisCompletionNotice", cancellationToken,
                admitExact: true); // today's line is admitted without waiting (Stage 4)
            return;
        }
        var notice = PacketBuilder.CenteredAnnouncement(announcement);
        var writes = new List<(ClientSession Session, Task Write)>();
        lock (_gate)
        {
            foreach (var context in _sessions.Values.Where(context => context.WorldReady &&
                context.RealmId == request.RealmId &&
                IsCurrentAccountSession(context.AccountId, context.Session, context.Ownership)))
            {
                // Stage 4: the realm-wide banner is cosmetic; a bystander with a full queue misses it rather than
                // being disconnected over another party's completion.
                if (context.Session.TryAdmitExact(notice, out var write)) writes.Add((context.Session, write));
            }
        }
        foreach (var write in writes) await ObserveAtlantisRewardWriteAsync(write.Session, write.Write);
    }

    private static async Task ObserveAtlantisRewardWriteAsync(ClientSession session, Task write)
    {
        try { await write; }
        catch (Exception) { session.Disconnect(); }
    }
}
