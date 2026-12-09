using Godswar.Server.Networking;

namespace Godswar.Server.Game;

internal sealed partial class GameSessionRegistry
{
    internal async Task<PreparedPveMonsterKillReward?>
        PrepareClaimedMonsterKillRewardAsync(
            ClientSession sourceSession,
            MonsterDamageResult damageResult)
    {
        ArgumentNullException.ThrowIfNull(sourceSession);
        ArgumentNullException.ThrowIfNull(damageResult);

        Func<MonsterDamageResult,
            Task<PreparedPveMonsterKillReward?>>? prepare = null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sourceSession, out var source))
            {
                return null;
            }

            var claimantCharacterId =
                damageResult.FirstHitCharacterId ?? source.CharacterId;
            var claimant = _sessions.Values.SingleOrDefault(candidate =>
                candidate.CharacterId == claimantCharacterId &&
                candidate.WorldReady &&
                !candidate.Session.IsDisconnected &&
                candidate.RealmId == source.RealmId &&
                candidate.WorldInstanceId == source.WorldInstanceId &&
                candidate.MapId == source.MapId);
            // RECONNECT: a first hitter who has since left (logged out, or
            // dropped and not yet back) cannot settle the kill. Without a
            // claimant nobody did, so the monster stayed at 0 HP, never died
            // for the clients and never scored (a stalled Atlantis run). The
            // killer settles it instead; a first hitter who is still here
            // keeps the kill as before.
            // A claimant found without a bound preparer cannot settle either.
            if (claimant?.PreparePveMonsterKillReward is null &&
                claimantCharacterId != source.CharacterId &&
                source.WorldReady &&
                !source.Session.IsDisconnected)
            {
                Console.WriteLine(
                    "[reward] first hitter cannot settle, killer settles " +
                    $"monster={damageResult.ObjectId} " +
                    $"first-hit={claimantCharacterId} " +
                    $"killer={source.CharacterId}");
                claimant = source;
            }
            prepare = claimant?.PreparePveMonsterKillReward;
        }

        return prepare is null
            ? null
            : await prepare(damageResult);
    }
}
