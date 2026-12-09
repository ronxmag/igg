namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    // IG3B (the admin 25 Nov: "No, keep the bonus's original end time."): the editor's Respawn now / Reset timer move only the
    // world boss's return, never the killers' area EXP bonus. expires_at stays the end of the bonus (and the boss's
    // natural return); the new respawn_at, when set, is when the boss returns instead. NULL = at expires_at, so every
    // existing row behaves exactly as before. A new kill clears it (PostgresWorldBossAreaControlStore upsert). Schema
    // only: no row is changed here. Idempotent. Migration ids must be an exact prefix of the catalogue, so this ships
    // after W35's 247-249, and an older binary starts on this database only after the undo below.
    // Undo (any GM-moved return goes back to expires_at):
    //   ALTER TABLE public.faction_area_experience_control DROP CONSTRAINT IF EXISTS ck_faction_area_control_respawn_at,
    //     DROP COLUMN IF EXISTS respawn_at;
    //   DELETE FROM public.schema_migrations WHERE migration_id = '20261125_250_world_boss_respawn_override';
    private static PostgresSchemaMigration CreateWorldBossRespawnOverride() => new(
        "20261125_250_world_boss_respawn_override",
        "Let a GM move a world boss's return without moving the end of its area EXP bonus",
        """
        ALTER TABLE public.faction_area_experience_control
            ADD COLUMN IF NOT EXISTS respawn_at timestamp with time zone NULL;

        DO $$ BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conname = 'ck_faction_area_control_respawn_at'
                  AND conrelid = 'public.faction_area_experience_control'::regclass
            ) THEN
                ALTER TABLE public.faction_area_experience_control
                    ADD CONSTRAINT ck_faction_area_control_respawn_at
                    CHECK (respawn_at IS NULL OR respawn_at >= activated_at);
            END IF;
        END $$;

        COMMENT ON COLUMN public.faction_area_experience_control.respawn_at IS
            'IG3B: when the world boss returns after a GM Respawn now / Reset timer; NULL = at expires_at. expires_at stays the end of the killers'' area EXP bonus. A new kill clears it.';
        """);
}
