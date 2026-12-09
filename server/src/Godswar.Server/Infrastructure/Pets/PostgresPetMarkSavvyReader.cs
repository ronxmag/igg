using Godswar.Server.State;
using Npgsql;

namespace Godswar.Server.Infrastructure.Pets;

/// <summary>
/// PET-MARK (8 Dec 2026): the one database read of a pet's Mark Savvy
/// (effects 43-48), shared by the owner-Merge commit, the learn/unlearn
/// rebuild and the startup reconciler so all three agree. The join mirrors
/// PostgresCharacterPetLearnedSkillProjectionSql: the published learned-skill
/// revision, active rows only, priority = skill_rank, and the highest rank
/// step the pet has reached. It does not require the pet to be summoned.
/// </summary>
internal static class PostgresPetMarkSavvyReader
{
    public static async Task<PetSavvy> ReadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long petId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT curve.effect, step.absolute_value
            FROM public.character_pets pet
            JOIN public.character_pet_skills skill
              ON skill.pet_id = pet.id
             AND skill.is_active
            JOIN public.pet_skill_curve_definitions curve
              ON curve.revision = (
                  SELECT publication.revision
                  FROM public.pet_skill_content_publication publication
                  WHERE publication.singleton
              )
             AND curve.first_runtime_skill_id = skill.skill_id
             AND curve.priority = skill.skill_rank
            JOIN LATERAL (
                SELECT candidate.absolute_value
                FROM public.pet_skill_curve_steps candidate
                WHERE candidate.revision = curve.revision
                  AND candidate.family_type = curve.family_type
                  AND candidate.priority = curve.priority
                  AND candidate.minimum_pet_rank::numeric <= pet.rank
                ORDER BY candidate.minimum_pet_rank DESC
                LIMIT 1
            ) step ON true
            WHERE pet.id = @petId
              AND curve.family_type BETWEEN @firstFamily AND @lastFamily
              AND curve.effect BETWEEN @firstEffect AND @lastEffect
            ORDER BY skill.slot_index;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("petId", petId);
        command.Parameters.AddWithValue("firstFamily", PetMarkSavvyPolicy.FirstFamilyType);
        command.Parameters.AddWithValue("lastFamily", PetMarkSavvyPolicy.LastFamilyType);
        command.Parameters.AddWithValue("firstEffect", PetMarkSavvyPolicy.FirstEffect);
        command.Parameters.AddWithValue("lastEffect", PetMarkSavvyPolicy.LastEffect);
        var total = PetSavvy.Zero;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            total = PetMarkSavvyPolicy.Add(
                total,
                Convert.ToInt32(reader.GetValue(0)),
                reader.GetDecimal(1));
        }
        return total;
    }
}
