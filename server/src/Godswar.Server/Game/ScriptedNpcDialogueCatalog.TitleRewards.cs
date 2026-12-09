using Godswar.Server.Application.Titles;
using Godswar.Server.Infrastructure.EventsNpc;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

/// <summary>
/// TITLE-REWARDS (W65, the admin np2b o2): the Title Expert's "Title Rewards" page (function 13, NpcFunDesaward.lua).
/// Page 1 (buttons 1-5 = Leveling, Quest, Attribute, Ranking, Event) answers 601 when the character holds no title
/// of that type, else one button (SubID 1000). Clicking it claims every unclaimed, still-held title of that type
/// that was earned in play from the release on (<see cref="TitleRewardPolicy"/>), in one transaction: bound items
/// (quantity 1 each), B-Gold, Hard Points and Medals, plus the claim marks. A full bag pays nothing (502) and the
/// rewards stay claimable. Page 3 shows 510; one personal game-log line names what was paid; no pop-up.
/// Button 6 (Title Exchange), and every button while <c>npc.title_rewards</c> is 0, answer 600 as before.
/// </summary>
internal sealed partial class GameClientHandler
{
    private sealed record TitleRewardOutcome(
        int Line,
        TitleRewardPolicy.Reward? Paid = null,
        IReadOnlyList<string>? Claimed = null);

    private async Task<bool> TryHandleTitleRewardAsync(
        NpcSpawnDefinition npc,
        ScriptedNpcDialogue dialogue,
        int dialogIndex,
        int newestClick,
        int? pageOne,
        CancellationToken cancellationToken)
    {
        // A page-one button (1-6) is read as page one even right after page two (the client may go back without a new
        // opening request); 1000, the only page-two button, is never one of them (review nit).
        if (TitleExpertPolicy.RewardPageOneButtons.Contains(newestClick))
        {
            if (!TitleRewardPolicy.IsEnabled() || !TitleRewardPolicy.IsTypeButton(newestClick))
            {
                await SendScriptedNpcDialogueReplyAsync(
                    npc, dialogue, dialogIndex, newestClick, [TitleRewardPolicy.NotReleasedLine], cancellationToken);
                return true;
            }

            var holds = await CountHeldTitlesOfTypeAsync(newestClick, cancellationToken);
            if (holds is null or 0)
            {
                Console.WriteLine(
                    $"[title-rewards] page type={newestClick} character={_character!.Name} held=0 reply={TitleRewardPolicy.NoTitlesLine}");
                await SendScriptedNpcDialogueReplyAsync(npc, dialogue, dialogIndex, newestClick,
                    [holds is null ? TitleRewardPolicy.ErrorLine : TitleRewardPolicy.NoTitlesLine], cancellationToken);
                return true;
            }

            _titleFortunePage = (npc.InteractionId, dialogue.FunctionNumber, newestClick);
            await SendScriptedNpcDialogueReplyAsync(
                npc, dialogue, dialogIndex, newestClick, [TitleRewardPolicy.ClaimButton], cancellationToken);
            return true;
        }

        if (pageOne is { } type && TitleRewardPolicy.IsTypeButton(type) && newestClick == TitleRewardPolicy.ClaimButton)
        {
            if (!TitleRewardPolicy.IsEnabled())
            {
                await SendScriptedNpcDialogueReplyAsync(
                    npc, dialogue, dialogIndex, newestClick, [TitleRewardPolicy.NotReleasedLine], cancellationToken);
                return true;
            }

            await ClaimTitleRewardsAsync(npc, dialogue, dialogIndex, type, cancellationToken);
            return true;
        }

        return false;
    }

    /// <summary>How many titles of this page type the character holds (any source); null when the store failed.</summary>
    private async Task<int?> CountHeldTitlesOfTypeAsync(int type, CancellationToken cancellationToken)
    {
        var ids = TitleRewardPolicy.TitleIdsOfType(type);
        try
        {
            return await RunEventsNpcAsync<int?>(async tx =>
            {
                tx.Rollback(); // read only
                return Convert.ToInt32(await tx.ScalarAsync(
                    "SELECT count(*) FROM public.character_title_entitlements WHERE character_id = @c AND title_id = ANY(@ids);",
                    ("ids", ids)));
            }, null, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[title-rewards] read failed character={_character?.Name}: {error.Message}");
            return null;
        }
    }

    private async Task ClaimTitleRewardsAsync(
        NpcSpawnDefinition npc,
        ScriptedNpcDialogue dialogue,
        int dialogIndex,
        int type,
        CancellationToken cancellationToken)
    {
        var character = _character!;
        var ids = TitleRewardPolicy.TitleIdsOfType(type);
        var completedQuests = character.QuestCompletedIds.ToArray();
        TitleRewardOutcome outcome;
        try
        {
            outcome = await RunEventsNpcAsync(async tx =>
            {
                var rows = await tx.RowsAsync("""
                    SELECT c.title_id, c.award_key
                    FROM public.character_title_reward_claims c
                    WHERE c.character_id = @c AND c.claimed_at IS NULL AND c.title_id = ANY(@ids)
                      AND EXISTS (SELECT 1 FROM public.character_title_entitlements e
                                  WHERE e.character_id = @c AND e.title_id = c.title_id)
                    ORDER BY c.earned_at, c.title_id, c.award_key
                    FOR UPDATE OF c;
                    """, ("ids", ids));
                var payable = rows
                    .Select(static row => (TitleId: (uint)Convert.ToInt32(row[0]), Key: (string)row[1]!))
                    .Where(row => TitleRewardPolicy.Find(row.TitleId) is not null &&
                                  TitleRewardPolicy.QuestStillDone(row.TitleId, completedQuests))
                    .ToArray();
                if (payable.Length == 0)
                {
                    tx.Rollback();
                    var anyClaimed = await tx.ScalarAsync("""
                        SELECT EXISTS (SELECT 1 FROM public.character_title_reward_claims
                                       WHERE character_id = @c AND title_id = ANY(@ids) AND claimed_at IS NOT NULL);
                        """, ("ids", ids)) is true;
                    return new TitleRewardOutcome(anyClaimed
                        ? TitleRewardPolicy.AlreadyClaimedLine
                        : TitleRewardPolicy.NothingToClaimLine);
                }

                var total = TitleRewardPolicy.Sum(payable.Select(static row => TitleRewardPolicy.Find(row.TitleId)!.Reward));
                // All or nothing: a bag that cannot take every item pays nothing (the claim marks roll back too).
                foreach (var item in total.Items)
                {
                    if (!await tx.GrantAsync(item, 1, bound: true))
                    {
                        tx.Rollback();
                        return new TitleRewardOutcome(TitleRewardPolicy.BagFullLine);
                    }
                }

                if (total.BindingGold > 0)
                {
                    await tx.AddBindingGoldAsync(total.BindingGold);
                }

                if (total.HardPoints > 0)
                {
                    await tx.ScalarAsync("""
                        UPDATE public.character_base
                        SET exchange_point = LEAST(COALESCE(exchange_point, 0)::bigint + @n, 2147483647)::integer,
                            wallet_revision = wallet_revision + 1
                        WHERE id = @c;
                        """, ("n", (long)total.HardPoints));
                }

                if (total.Medals > 0)
                {
                    await tx.ScalarAsync("""
                        UPDATE public.character_base
                        SET exchange_medal = LEAST(COALESCE(exchange_medal, 0)::bigint + @n, 2147483647)::integer,
                            wallet_revision = wallet_revision + 1
                        WHERE id = @c;
                        """, ("n", (long)total.Medals));
                }

                var claimed = new List<string>(payable.Length);
                foreach (var (titleId, key) in payable)
                {
                    var marked = await tx.ScalarAsync("""
                        UPDATE public.character_title_reward_claims
                        SET claimed_at = transaction_timestamp(), reward = @r::jsonb
                        WHERE character_id = @c AND title_id = @t AND award_key = @k AND claimed_at IS NULL
                        RETURNING 1;
                        """, ("r", TitleRewardPolicy.RewardJson(TitleRewardPolicy.Find(titleId)!.Reward)),
                        ("t", (int)titleId), ("k", key));
                    if (marked is null)
                    {
                        tx.Rollback();
                        return new TitleRewardOutcome(TitleRewardPolicy.ErrorLine);
                    }

                    claimed.Add($"{titleId}:{key}");
                }

                return new TitleRewardOutcome(TitleRewardPolicy.ObtainedLine, total, claimed);
            }, new TitleRewardOutcome(TitleRewardPolicy.ErrorLine), cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[title-rewards] claim failed character={character.Name} type={type}: {error.Message}");
            outcome = new TitleRewardOutcome(TitleRewardPolicy.ErrorLine);
        }

        var paid = outcome.Paid;
        Console.WriteLine(
            $"[title-rewards] claim character={character.Name} id={character.Id} type={type} line={outcome.Line} " +
            $"claimed=[{string.Join(',', outcome.Claimed ?? [])}] b-gold={paid?.BindingGold ?? 0} " +
            $"hard-points={paid?.HardPoints ?? 0} medals={paid?.Medals ?? 0} items=[{string.Join(',', paid?.Items ?? [])}]");
        if (paid is not null)
        {
            // The rewards are committed: a refresh or log-line failure must not cost the page-3 answer.
            try
            {
                await RefreshAfterEventsNpcAsync([], cancellationToken); // no per-item "obtained" lines: one line below
                if ((paid.HardPoints > 0 || paid.Medals > 0) && _character is { } refreshed &&
                    PacketBuilder.PlayerDetail(refreshed) is { Length: > 0 } detail)
                {
                    await _session.SendAsync(detail, cancellationToken, "TitleRewardPoints", framed: false);
                }

                await _session.SendAsync(
                    PacketBuilder.PersonalGameLog(TitleRewardPolicy.GameLogLine(paid)), cancellationToken, "TitleRewardLog");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Console.Error.WriteLine($"[title-rewards] refresh after claim failed character={character.Name}: {error.Message}");
            }
        }

        await SendScriptedNpcDialogueReplyAsync(npc, dialogue, dialogIndex, TitleRewardPolicy.ClaimButton,
            [outcome.Line], cancellationToken);
    }
}
