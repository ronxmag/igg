using System.Globalization;
using Godswar.Server.Application.Operators;
using Godswar.Server.Application.Talents;
using Npgsql;

namespace Godswar.Server.Infrastructure.Operators;

// AUTOSKILL-TALENTS (the admin 27 Nov as2): the database half of /autoskill. One transaction under the character row lock:
// read the published content (skills, skill books with their Camp, the class's talents), the character's level,
// class, faction, talent points, skills and talent ranks, plan with the shared rule (AutoskillSkillPlanner,
// AutoskillTalentPlanner: the editor's Auto-skill rule) and write it. The caller (the character's own handler) reloads
// the session and refreshes the client afterwards.
//  * skills: each changed family becomes exactly one row (source 'gm-autoskill');
//  * talents: ranks only go up; W15: outbox_revision is never written (the talent outbox stream is strict; the editor
//    writes ranks the same way); the points spent come off character_base.SkillPoint in the same transaction and
//    progression_reward_revision advances, as the /admin/progression talent-points write does.
internal sealed partial class PostgresOperatorStore
{
    // The gameplay content revision this process pinned at start-up (Program.cs), so /autoskill plans from the skills
    // and talents the running server loads (login SkillsQuery/TalentsQuery, the talent upgrade); null = the publication.
    internal static string? PinnedGameplayRevision { get; set; }

    private const string AutoskillRevision =
        "COALESCE(@gameplayContentRevision, (SELECT revision FROM public.gameplay_content_publication WHERE family = 'gameplay'))";

    public async Task<OperatorAutoskillResult> ApplyAutoskillAsync(
        int characterId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        int profession, camp, level, points;
        await using (var command = new NpgsqlCommand(
            """
            SELECT profession::integer, camp::integer, fighter_job_lv::integer, "SkillPoint", lifecycle_state::text
            FROM public.character_base
            WHERE id = @id
            FOR UPDATE;
            """,
            connection,
            transaction))
        {
            command.Parameters.AddWithValue("id", characterId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return OperatorAutoskillResult.Refused(OperatorItemOutcome.CharacterNotFound, "character not found");
            }

            if (!reader.IsDBNull(4) && reader.GetString(4) != "active")
            {
                return OperatorAutoskillResult.Refused(OperatorItemOutcome.Refused, "the character is not active");
            }

            profession = reader.GetInt32(0);
            camp = reader.GetInt32(1);
            level = reader.GetInt32(2);
            points = reader.GetInt32(3);
        }

        var skills = new List<AutoskillSkillDefinition>();
        await using (var command = new NpgsqlCommand(
            $"""
            SELECT skill_id, base_name, COALESCE(skill_level, 0)::integer, class_ids::integer[],
                   COALESCE(min_level, 1), max_level
            FROM public.gameplay_skill_combat_definitions
            WHERE revision = {AutoskillRevision};
            """,
            connection,
            transaction))
        {
            Godswar.Server.Infrastructure.Database.PostgresGameplayContentBinding.AddParameter(command, PinnedGameplayRevision);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                skills.Add(new AutoskillSkillDefinition(
                    reader.GetInt32(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetInt32(2),
                    reader.GetFieldValue<int[]>(3),
                    reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5)));
            }
        }

        var books = new List<AutoskillSkillBook>();
        await using (var command = new NpgsqlCommand(
            $"""
            SELECT b.skill_id, t.stats->>'Camp'
            FROM public.gameplay_skill_book_definitions b
            LEFT JOIN public.item_templates t ON t.id = b.item_id
            WHERE b.revision = {AutoskillRevision};
            """,
            connection,
            transaction))
        {
            Godswar.Server.Infrastructure.Database.PostgresGameplayContentBinding.AddParameter(command, PinnedGameplayRevision);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                // as the editor's skills.book_camps: null, "" or "-1" = any faction, else the number (bad data throws)
                var text = reader.IsDBNull(1) ? null : reader.GetString(1);
                int? bookCamp = string.IsNullOrEmpty(text) || text == "-1"
                    ? null
                    : int.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
                books.Add(new AutoskillSkillBook(reader.GetInt32(0), bookCamp));
            }
        }

        var classTalents = new List<(AutoskillTalentDefinition Talent, int TreeOrder)>();
        await using (var command = new NpgsqlCommand(
            $"""
            SELECT id, name, effect_type, effect_value, prefix_id, required_prefix_rank, required_total_rank,
                   tree_order::integer
            FROM public.gameplay_talent_definitions
            WHERE class_id = @profession
              AND revision = {AutoskillRevision};
            """,
            connection,
            transaction))
        {
            command.Parameters.AddWithValue("profession", checked((short)profession));
            Godswar.Server.Infrastructure.Database.PostgresGameplayContentBinding.AddParameter(command, PinnedGameplayRevision);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                classTalents.Add((new AutoskillTalentDefinition(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetDecimal(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.GetInt32(6)), reader.GetInt32(7)));
            }
        }

        var talents = AutoskillTalentPlanner
            .LoadOrder(profession, classTalents, static t => t.Talent.Id, static t => t.TreeOrder)
            .Select(static t => t.Talent)
            .ToList();

        var currentSkills = new List<int>();
        await using (var command = new NpgsqlCommand(
            "SELECT skill_id FROM public.character_skills WHERE user_id = @id;", connection, transaction))
        {
            command.Parameters.AddWithValue("id", characterId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                currentSkills.Add(reader.GetInt32(0));
            }
        }

        var ranks = new Dictionary<int, int>();
        await using (var command = new NpgsqlCommand(
            "SELECT talent_id, rank::integer FROM public.character_talents WHERE user_id = @id;", connection, transaction))
        {
            command.Parameters.AddWithValue("id", characterId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ranks[reader.GetInt32(0)] = reader.GetInt32(1);
            }
        }

        var skillPlan = AutoskillSkillPlanner.Plan(profession, camp, level, skills, books, currentSkills);
        var talentPlan = AutoskillTalentPlanner.Plan(
            profession,
            level,
            points,
            talents,
            ranks,
            TalentProgression.CalculateUpgradeCost);

        foreach (var change in skillPlan.Changes)
        {
            await using var delete = new NpgsqlCommand(
                "DELETE FROM public.character_skills WHERE user_id = @id AND skill_id = ANY(@ids);",
                connection,
                transaction);
            delete.Parameters.AddWithValue("id", characterId);
            delete.Parameters.AddWithValue("ids", change.FamilyIds.ToArray());
            await delete.ExecuteNonQueryAsync(cancellationToken);

            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO public.character_skills (user_id, skill_id, skill_level, source)
                VALUES (@id, @skill, @level, 'gm-autoskill');
                """,
                connection,
                transaction);
            insert.Parameters.AddWithValue("id", characterId);
            insert.Parameters.AddWithValue("skill", change.ToId);
            insert.Parameters.AddWithValue("level", checked((short)change.ToLevel));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var step in talentPlan.Changes)
        {
            await using var upsert = new NpgsqlCommand(
                """
                INSERT INTO public.character_talents (user_id, talent_id, rank, updated_at)
                VALUES (@id, @talent, @rank, now())
                ON CONFLICT (user_id, talent_id) DO UPDATE
                SET rank = EXCLUDED.rank,
                    updated_at = now()
                WHERE character_talents.rank < EXCLUDED.rank;
                """,
                connection,
                transaction);
            upsert.Parameters.AddWithValue("id", characterId);
            upsert.Parameters.AddWithValue("talent", step.TalentId);
            upsert.Parameters.AddWithValue("rank", checked((short)step.ToRank));
            if (await upsert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidDataException($"The auto-skill talent {step.TalentId} write was not exact.");
            }
        }

        if (talentPlan.Changes.Count > 0)
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE public.character_base
                SET "SkillPoint" = @left,
                    progression_reward_revision = progression_reward_revision + 1
                WHERE id = @id
                  AND "SkillPoint" = @before;
                """,
                connection,
                transaction);
            update.Parameters.AddWithValue("id", characterId);
            update.Parameters.AddWithValue("left", talentPlan.Left);
            update.Parameters.AddWithValue("before", points);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidDataException("The auto-skill talent-point write was not exact.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new OperatorAutoskillResult(
            OperatorItemOutcome.Done,
            $"skills={skillPlan.Changes.Count} talents={talentPlan.Changes.Count} spent={talentPlan.Spent} left={talentPlan.Left}",
            skillPlan,
            talentPlan,
            points,
            level,
            profession);
    }
}
