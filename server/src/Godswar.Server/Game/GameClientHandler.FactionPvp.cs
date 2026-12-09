using Godswar.Server.State;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

/// <summary>
/// FACTION-PVP (the admin 27 Nov 2026): the per-player side of open-world faction PvP.
/// </summary>
/// <remarks>
/// 1. The PK-mode byte (<see cref="PlayerPkModeProjection"/>) depends on where a player stands (safe rectangles, north
///    camp safe zones) and on his level and peace item. Map entry frames already carry the right byte; after every walk
///    the byte is recomputed and, when it changed, a fresh 10166 goes to the player and to everyone on the map, so other
///    clients see him become protected (or attackable) at a safe-area edge.
/// 2. Honor for an opposite-faction kill on an open field map (<see cref="FactionKillHonorLedger"/>). The victim loses
///    nothing (the original game took nothing either).
/// </remarks>
internal sealed partial class GameClientHandler
{
    private short _factionPvpProjectionMap = -1;
    private byte? _factionPvpProjectedMode;

    private async Task UpdateFactionPvpProjectionAsync(CancellationToken cancellationToken)
    {
        if (_character is not { } character)
        {
            return;
        }

        var mode = PlayerPkModeProjection.For(character);
        if (character.CurrentMap != _factionPvpProjectionMap || !_worldPresenceAnnounced || IsMapTransitionPending)
        {
            // Not shown to the map yet (or between maps): the presence frames will carry the byte for this spot.
            _factionPvpProjectionMap = character.CurrentMap;
            _factionPvpProjectedMode = mode;
            return;
        }
        if (mode == _factionPvpProjectedMode)
        {
            return;
        }

        var before = _factionPvpProjectedMode;
        _factionPvpProjectedMode = mode;
        Console.WriteLine(
            $"[faction-pvp] pk mode {before?.ToString() ?? "-"} -> {mode?.ToString() ?? "-"} character={character.Name} " +
            $"map={character.CurrentMap} x={character.PositionX:0.0} z={character.PositionZ:0.0} level={character.Level}");
        try
        {
            await _session.SendAsync(
                BuildLocalPlayerStatusUpdate(),
                cancellationToken,
                "FactionPvpLocalMode");
            var aggregate = (await _registry.GetStatusSnapshotAsync(
                _session, DateTimeOffset.UtcNow, cancellationToken)).Aggregate;
            var objectId = CurrentPlayerObjectId;
            await BroadcastCampAwareAsync( // ITEMS-HERMES
                character.CurrentMap,
                viewerCamp => PacketBuilder.RemotePlayerStatusUpdate(
                    character,
                    objectId,
                    aggregate,
                    _registry.TrainingDummySpawnPkMode(character),
                    viewerCamp),
                cancellationToken,
                "FactionPvpRemoteMode");
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Console.WriteLine($"[faction-pvp] mode refresh not sent character={character.Name}: {error.GetType().Name}");
        }
    }

    /// <summary>The faction-kill rule: an opposite-faction kill on a faction PvP map whose switch is on.</summary>
    private bool IsFactionKillRewardable(GameCharacter killer, QuestPlayerDeath victim) =>
        victim.KillerId == killer.Id &&
        victim.VictimId != killer.Id &&
        victim.Camp != killer.Camp &&
        killer.Camp is Godswar.Server.State.GameDefaults.SpartaCamp or Godswar.Server.State.GameDefaults.AthensCamp &&
        victim.Camp is Godswar.Server.State.GameDefaults.SpartaCamp or Godswar.Server.State.GameDefaults.AthensCamp &&
        victim.KillerMap == victim.VictimMap &&
        victim.KillerMap is >= 0 and <= byte.MaxValue &&
        // PVP-MAPS (the admin pv2c o1): every faction PvP map while its own switch is on (field maps: pvp.open_world;
        // battlefields, Troy, Parnassus: pvp.battlefields; Cursed Zone: pvp.event_cursed). Same caps everywhere.
        FactionPvpZones.IsFactionPvpOn((short)victim.KillerMap) &&
        BattlefieldStore is not null;

    private (int Amount, string Reason) RecordFactionKill(GameCharacter killer, QuestPlayerDeath victim) =>
        FactionKillHonorLedger.Shared.Record(
            killer.AccountId,
            victim.VictimAccountId,
            killer.Level,
            victim.Level,
            FactionPvpRules.KillHonorDailyCap,
            DateTimeOffset.UtcNow,
            sameAccountCounts: Godswar.Server.Application.Accounts.MultiLoginRates.Enabled); // MULTILOGIN-POLICY ml4

    /// <summary>
    /// KILL-REPUTATION (W58, the admin pv2d o2): with pvp.kill_pays_reputation on, prices the kill when it is credited
    /// (same ledger and caps as the Honor) and offers a positive amount to the death publisher for the killer's
    /// 10027. Null when the switch is off or the kill is not a rewardable faction kill (then nothing changes).
    /// </summary>
    private FactionKillReputationAward? PriceFactionKillReputation(QuestPlayerDeath victim)
    {
        if (!FactionPvpRules.KillPaysReputation || _character is not { } killer ||
            !IsFactionKillRewardable(killer, victim))
        {
            return null;
        }

        var (amount, reason) = RecordFactionKill(killer, victim);
        FactionKillLineAward? line = null;
        if (amount > 0)
        {
            line = new FactionKillLineAward(amount);
            _registry.OfferFactionKillLine(_session, victim.VictimId, line);
        }
        return new FactionKillReputationAward(amount, FactionKillReputationAward.PlayerReason(reason), line);
    }

    private async Task AwardFactionKillHonorAsync(QuestPlayerDeath victim, CancellationToken cancellationToken)
    {
        if (victim.ReputationAward is { } reputationAward)
        {
            await AwardFactionKillReputationAsync(victim, reputationAward, cancellationToken);
            return;
        }
        if (_character is not { } killer ||
            !IsFactionKillRewardable(killer, victim) ||
            BattlefieldStore is not { } store)
        {
            return;
        }

        var (honor, reason) = RecordFactionKill(killer, victim);
        Console.WriteLine(
            $"[faction-pvp] kill killer={killer.Name} level={killer.Level} victim={victim.VictimName} " +
            $"level={victim.Level} map={victim.KillerMap} honor={honor} ({reason})");
        try
        {
            if (honor <= 0)
            {
                await SendInfoLineAsync($"You defeated {victim.VictimName}. No Honor ({reason}).", InfoTabOther,
                    cancellationToken);
                return;
            }

            var receipt = await store.AddFactionKillHonorAsync(killer.Id, honor, cancellationToken);
            if (receipt is null)
            {
                return;
            }

            if (killer.MedusaRewardRevision <= receipt.RewardRevisionAfter)
            {
                killer.MedusaHonorPoints = receipt.HonorAfter;
                killer.MedusaRewardRevision = receipt.RewardRevisionAfter;
                _registry.UpdateCharacter(_session, killer, advanceWorldRevision: false);
                var detail = PacketBuilder.PlayerDetail(killer);
                if (detail.Length > 0)
                {
                    await _session.SendAsync(detail, cancellationToken, "FactionKillHonor", framed: false);
                }
            }
            await SendInfoLineAsync($"You defeated {victim.VictimName}: +{honor} Honor.", InfoTabOther,
                cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The kill itself and the quest credit that follows must never fail on the Honor.
            Console.Error.WriteLine($"[faction-pvp] honor failed character={killer.Name}: {error.Message}");
        }
    }

    /// <summary>
    /// KILL-REPUTATION (W58): pays the priced Reputation into character_base.prestige (atomic add). When the killer's
    /// 10027 carried the gain, the client already added it and printed its own line: no server line, and the absolute
    /// PlayerDetail goes out only when that 10027 has certainly been sent first (else the next refresh corrects it).
    /// When no 10027 carried it (another death path), a PlayerDetail with the new total and a "+N Reputation" line.
    /// </summary>
    private async Task AwardFactionKillReputationAsync(
        QuestPlayerDeath victim, FactionKillReputationAward award, CancellationToken cancellationToken)
    {
        // Withdraw an offer no death publisher took (its 10027 went out without the gain). When a publisher took it,
        // wait (briefly) until its 10027 is on the socket, so the absolute total below always follows it.
        var nativeLine = false;
        var nativeLineSent = false;
        if (award.Line is { } line && !_registry.TryWithdrawFactionKillLine(_session, victim.VictimId, line))
        {
            try
            {
                nativeLineSent = await line.Completion.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
                nativeLine = nativeLineSent;
            }
            catch (TimeoutException)
            {
                // Still sending: the 10027 will add the gain; skip the absolute refresh and the text line.
                nativeLine = true;
            }
            catch (OperationCanceledException)
            {
                // Session ending: the death is already dequeued, so pay it now (DB only), then end as asked.
                if (award.Amount > 0 && BattlefieldStore is { } closingStore)
                {
                    try
                    {
                        await closingStore.AddFactionKillReputationAsync(victim.KillerId, award.Amount,
                            CancellationToken.None);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        Console.Error.WriteLine(
                            $"[faction-pvp] reputation failed at shutdown killer-id={victim.KillerId}: {error.Message}");
                    }
                }
                throw;
            }
        }
        if (_character is not { } killer || BattlefieldStore is not { } store)
        {
            return;
        }

        Console.WriteLine(
            $"[faction-pvp] kill killer={killer.Name} level={killer.Level} victim={victim.VictimName} " +
            $"level={victim.Level} map={victim.KillerMap} reputation={award.Amount} ({award.Reason}) " +
            $"kill-line={(nativeLine ? (nativeLineSent ? "10027" : "10027-pending") : "text")}");
        try
        {
            if (award.Amount <= 0)
            {
                await SendInfoLineAsync($"You defeated {victim.VictimName}. No Reputation ({award.Reason}).",
                    InfoTabOther, cancellationToken);
                return;
            }

            var receipt = await store.AddFactionKillReputationAsync(killer.Id, award.Amount, cancellationToken);
            if (receipt is null || receipt.ReputationAfter < 0)
            {
                Console.Error.WriteLine(
                    $"[faction-pvp] reputation not written character={killer.Name} amount={award.Amount}");
                if (nativeLineSent)
                {
                    // The client already added the gain: put its row back on the stored total.
                    await SendReputationDetailAsync(killer, cancellationToken);
                }
                return;
            }

            killer.Reputation = receipt.ReputationAfter;
            _registry.UpdateCharacter(_session, killer, advanceWorldRevision: false);
            // Ordering (client RE): the 10027 ADDS the gain, so an absolute refresh must follow it, never precede it.
            if (!nativeLine || nativeLineSent)
            {
                await SendReputationDetailAsync(killer, cancellationToken);
            }
            if (!nativeLine)
            {
                await SendInfoLineAsync($"You defeated {victim.VictimName}: +{award.Amount} Reputation.", InfoTabOther,
                    cancellationToken);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The kill itself and the quest credit that follows must never fail on the Reputation.
            Console.Error.WriteLine($"[faction-pvp] reputation failed character={killer.Name}: {error.Message}");
        }
    }

    /// <summary>
    /// KILL-REPUTATION (W58): at session teardown, pays queued kills that were priced (their ledger use is spent) but
    /// not yet drained, into the database only (no packets), and withdraws their offers. Never throws.
    /// </summary>
    private async Task SettleQueuedFactionKillReputationAsync()
    {
        while (_questPlayerDeaths.TryDequeue(out var death))
        {
            if (death.ReputationAward is not { } award)
            {
                continue;
            }
            try
            {
                if (award.Line is { } line)
                {
                    _registry.TryWithdrawFactionKillLine(_session, death.VictimId, line);
                }
                if (award.Amount > 0 && BattlefieldStore is { } store)
                {
                    var receipt = await store.AddFactionKillReputationAsync(death.KillerId, award.Amount,
                        CancellationToken.None);
                    Console.WriteLine(
                        $"[faction-pvp] kill reputation settled at logout killer-id={death.KillerId} " +
                        $"victim={death.VictimName} reputation={award.Amount} total={receipt?.ReputationAfter}");
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(
                    $"[faction-pvp] reputation settle failed killer-id={death.KillerId}: {error.Message}");
            }
        }
    }

    private async Task SendReputationDetailAsync(GameCharacter character, CancellationToken cancellationToken)
    {
        var detail = PacketBuilder.PlayerDetail(character);
        if (detail.Length > 0)
        {
            await _session.SendAsync(detail, cancellationToken, "FactionKillReputation", framed: false);
        }
    }
}

/// <summary>KILL-REPUTATION (W58): a priced faction kill (Line = the offer to the death publisher, when positive).</summary>
internal sealed record FactionKillReputationAward(int Amount, string Reason, FactionKillLineAward? Line)
{
    /// <summary>The ledger's reasons, worded for a Reputation payment ("honor off" = the daily cap rate is 0).</summary>
    public static string PlayerReason(string ledgerReason) =>
        ledgerReason == "honor off" ? "kill rewards off" : ledgerReason;
}
