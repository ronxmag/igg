using System.Data;
using Godswar.Server.Application.WorldInstances;
using Npgsql;

namespace Godswar.Server.Infrastructure.WorldInstances;

internal sealed partial class PostgresAtlantisCompletionRewardStore
{
    private static async Task<bool> TryInsertSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AtlantisCompletionRewardRequest request, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO public.atlantis_completion_rewards (
                world_instance_id, admission_reservation_id, realm_id, request_hash,
                policy_revision, started_at_ticks, completed_at_ticks, final_score,
                hard_points, title_id, admitted_character_ids, character_ids, forfeited_character_ids, currency)
            VALUES (@instance, @reservation, @realm, @hash, @policy, @started, @completed,
                @score, @points, @title, @admitted, @characters, @forfeited, @currency)
            ON CONFLICT DO NOTHING RETURNING 1;
            """, connection, transaction);
        command.Parameters.AddWithValue("instance", request.WorldInstanceId.Value);
        command.Parameters.AddWithValue("reservation", request.AdmissionReservationId);
        command.Parameters.AddWithValue("realm", checked((short)request.RealmId.Value));
        command.Parameters.AddWithValue("hash", request.RequestHash);
        command.Parameters.AddWithValue("policy", AtlantisCompletionRewardPolicy.Revision);
        command.Parameters.AddWithValue("started", request.StartedAtUtc.UtcTicks);
        command.Parameters.AddWithValue("completed", request.CompletedAtUtc.UtcTicks);
        command.Parameters.AddWithValue("score", request.FinalScore);
        command.Parameters.AddWithValue("points", request.Award.HardPoints);
        command.Parameters.AddWithValue("title", checked((int)request.Award.TitleId));
        command.Parameters.AddWithValue("admitted", request.AdmittedCharacterIds.ToArray());
        command.Parameters.AddWithValue("characters", request.CharacterIds.ToArray());
        // RECONNECT (257): an admitted member who was not inside at the end forfeits his share.
        command.Parameters.AddWithValue("forfeited", request.ForfeitedCharacterIds.ToArray());
        command.Parameters.AddWithValue("currency", request.Award.CurrencyCode); // ATLANTIS-POINTS (W64)
        return await command.ExecuteScalarAsync(token) is int and 1;
    }

    private static async Task WriteMemberAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AtlantisCompletionRewardRequest request, AtlantisCompletionRewardMember member, CancellationToken token)
    {
        // ATLANTIS-POINTS (W64): Point pays exchange_point (the Character window's "Point" row). It does not move
        // wallet_revision: that revision must equal the highest character_currency_ledger row (wallet
        // reconciliation), and a ledger row needs a command_inbox id this settlement does not have. The balance
        // compare below and the Point Exchanger's own "exchange_point = @pointBefore" compare fence concurrent
        // writers instead, as medusa_reward_revision already fences Honor.
        var balanceColumn = member.Currency == AtlantisRewardCurrency.Point ? "exchange_point" : "medusa_honor_points";
        await using (var command = new NpgsqlCommand($"""
            UPDATE public.character_base
            SET {balanceColumn} = @after, medusa_reward_revision = @revision
            WHERE id = @character AND account_id = @account AND server_id = @realm AND lifecycle_state = 'active'
                AND COALESCE({balanceColumn}, 0) = @before AND medusa_reward_revision = @previousRevision;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("after", member.BalanceAfter);
            command.Parameters.AddWithValue("revision", member.RewardRevision);
            command.Parameters.AddWithValue("character", member.CharacterId);
            command.Parameters.AddWithValue("account", member.AccountId);
            command.Parameters.AddWithValue("realm", checked((short)request.RealmId.Value));
            command.Parameters.AddWithValue("before", member.BalanceBefore);
            command.Parameters.AddWithValue("previousRevision", member.RewardRevision - 1);
            if (await command.ExecuteNonQueryAsync(token) != 1)
                throw new DBConcurrencyException("A locked Atlantis reward character changed unexpectedly.");
        }
        await using (var command = new NpgsqlCommand("""
            INSERT INTO public.atlantis_completion_reward_members (
                world_instance_id, account_id, character_id, camp, honor_before, honor_after,
                reward_revision, awarded_title_id, currency)
            VALUES (@instance, @account, @character, @camp, @before, @after, @revision, @title, @currency);
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("instance", request.WorldInstanceId.Value);
            command.Parameters.AddWithValue("account", member.AccountId);
            command.Parameters.AddWithValue("character", member.CharacterId);
            command.Parameters.AddWithValue("camp", checked((short)member.Camp));
            command.Parameters.AddWithValue("before", member.BalanceBefore);
            command.Parameters.AddWithValue("after", member.BalanceAfter);
            command.Parameters.AddWithValue("revision", member.RewardRevision);
            command.Parameters.AddWithValue("title", checked((int)member.AwardedTitleId));
            command.Parameters.AddWithValue("currency", AtlantisCompletionRewardPolicy.CurrencyCode(member.Currency));
            if (await command.ExecuteNonQueryAsync(token) != 1)
                throw new InvalidDataException("An Atlantis reward member receipt was not inserted.");
        }
        // Only a completed run grants a title. An incomplete settlement records
        // its HardPoints with no title, and the ownership table accepts only the
        // two real title identities.
        if (member.AwardedTitleId == 0)
        {
            return;
        }
        // TITLE-REWARDS W65: a title this completion really added gets its reward row.
        await using (var command = new NpgsqlCommand($"""
            WITH granted AS (
                INSERT INTO public.atlantis_character_title_ownership (
                    character_id, title_id, source_world_instance_id, acquired_at)
                VALUES (@character, @title, @instance, @acquired)
                ON CONFLICT (character_id, title_id) DO NOTHING
                RETURNING character_id, title_id
            ), eligible AS (
                {Godswar.Server.Application.Titles.TitleRewardPolicy.EligibilityInsertSql("granted", Godswar.Server.Application.Titles.TitleRewardPolicy.SourceAtlantis)}
            )
            SELECT count(*) FROM granted;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("character", member.CharacterId);
            command.Parameters.AddWithValue("title", checked((int)member.AwardedTitleId));
            command.Parameters.AddWithValue("instance", request.WorldInstanceId.Value);
            command.Parameters.AddWithValue("acquired", request.CompletedAtUtc.UtcDateTime);
            await command.ExecuteNonQueryAsync(token);
        }
    }
}
