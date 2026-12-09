namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// RECONNECT (W51): an admitted Atlantis member who is not inside the run when
    /// it ends forfeits his share instead of blocking everyone's.
    /// </summary>
    /// <remarks>
    /// Migration 218 required <c>admitted_character_ids &lt;@ character_ids</c>,
    /// but the settlement pays only the characters still inside at the end
    /// (FreezeAtlantisRewardMembers, "offline is not present"; IGG: leaving during
    /// the mission forfeits the rewards). A party whose confirmed member had
    /// dropped or left was therefore refused as a whole (SQLSTATE 23514), retried
    /// for a minute and parked: nobody was paid. The absent admitted members are
    /// now recorded in <c>forfeited_character_ids</c>, and the rule is that every
    /// admitted member is either paid or forfeited, never both, and only an
    /// admitted member can forfeit. Existing rows get an empty list and already
    /// satisfy it (218 held for them); a re-apply after an undo backfills them. Undo:
    /// Development/reconnect-kills-2026-11-27/sql.
    /// </remarks>
    private static PostgresSchemaMigration
        CreateAtlantisForfeitedMembers() => new(
        "20261127_257_atlantis_forfeited_members",
        "Record absent admitted Atlantis members as forfeited instead of refusing the payout",
        """
        ALTER TABLE public.atlantis_completion_rewards
            ADD COLUMN IF NOT EXISTS forfeited_character_ids integer[] NOT NULL DEFAULT '{}';

        -- Rows written while 257 was live and then rolled back (the undo keeps the
        -- column but an old dll writes '{}') get their forfeiture back, so the
        -- validated rule below always holds on a re-apply.
        UPDATE public.atlantis_completion_rewards
        SET forfeited_character_ids = ARRAY(
            SELECT admitted.id FROM unnest(admitted_character_ids) AS admitted(id)
            WHERE admitted.id <> ALL(character_ids) ORDER BY admitted.id)
        WHERE NOT (admitted_character_ids <@ (character_ids || forfeited_character_ids));

        ALTER TABLE public.atlantis_completion_rewards
            DROP CONSTRAINT IF EXISTS ck_atlantis_completion_rewards_characters_admitted;
        ALTER TABLE public.atlantis_completion_rewards
            DROP CONSTRAINT IF EXISTS ck_atlantis_completion_rewards_forfeited;

        ALTER TABLE public.atlantis_completion_rewards
            ADD CONSTRAINT ck_atlantis_completion_rewards_characters_admitted
                CHECK (admitted_character_ids <@ (character_ids || forfeited_character_ids)),
            ADD CONSTRAINT ck_atlantis_completion_rewards_forfeited
                CHECK (forfeited_character_ids <@ admitted_character_ids AND
                       NOT (forfeited_character_ids && character_ids));
        """);
}
