namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    // SOFTDEL-NAMES (the admin 25 Nov, console eo8): a soft-deleted ACCOUNT (editor Delete, accounts.status = 2, restorable for
    // 30 days, then the gw-account-purge timer) frees its characters' names at once. The characters stay 'active' (a
    // tombstone would end marriages for good through character_marriages_end_on_tombstone and start the game's own
    // character purge), so the name index gets a narrower predicate instead: a character whose name_released_at is set
    // does not reserve its name. The editor sets it on soft delete and clears it on account Restore (after a rename
    // prompt when someone took the name meanwhile). Same index name, so the create path's unique-violation mapping
    // (PostgresGameStore.Characters) and the editor's race check keep working.
    // Guarded and idempotent: the column is added once, the index is rebuilt only while its predicate lacks the column,
    // and the backfill touches only active characters of accounts that are soft-deleted right now.
    // Undo (only while no released name was reused, i.e. no two unreleased-or-released active characters share a name in
    // any case; rename first otherwise): DROP INDEX public.ux_character_base_active_name_ci; CREATE UNIQUE INDEX
    // ux_character_base_active_name_ci ON public.character_base (lower(name)) WHERE lifecycle_state='active';
    // UPDATE public.character_base SET name_released_at = NULL; (the column may stay)
    // DELETE FROM public.schema_migrations WHERE migration_id = '20261125_252_soft_deleted_account_names';
    // Rollback to a pre-252 binary: run the whole undo above FIRST (or restore the pre-release DB backup). A pre-252
    // binary refuses to start while 252 is in schema_migrations, and with the narrowed index still in place its durable
    // create ("ON CONFLICT ... WHERE lifecycle_state = 'active'") would fail on every create. Only the column is harmless.
    // The DROP/CREATE INDEX takes an exclusive lock on character_base for a moment: release at zero players.
    private static PostgresSchemaMigration CreateSoftDeletedAccountNames() => new(
        "20261125_252_soft_deleted_account_names",
        "Release character names of soft-deleted accounts (name_released_at; narrower active-name index)",
        """
        ALTER TABLE public.character_base ADD COLUMN IF NOT EXISTS name_released_at timestamp with time zone;
        COMMENT ON COLUMN public.character_base.name_released_at IS
            'SOFTDEL-NAMES: set while the owning account is soft-deleted (editor Delete); the character keeps everything but does not reserve its name. Cleared by account Restore.';
        DO $softnames$
        BEGIN
            IF to_regclass('public.account_deletions') IS NOT NULL THEN
                UPDATE public.character_base c SET name_released_at = d.deleted_at
                FROM public.account_deletions d JOIN public.accounts a ON a.id = d.account_id
                WHERE c.account_id = d.account_id AND a.status = 2
                  AND c.lifecycle_state = 'active' AND c.name_released_at IS NULL;
            END IF;
            IF NOT EXISTS (
                SELECT 1 FROM pg_index i
                WHERE i.indexrelid = to_regclass('public.ux_character_base_active_name_ci')
                  AND pg_get_expr(i.indpred, i.indrelid) LIKE '%name_released_at%')
            THEN
                DROP INDEX IF EXISTS public.ux_character_base_active_name_ci;
                CREATE UNIQUE INDEX ux_character_base_active_name_ci
                    ON public.character_base (lower(name))
                    WHERE lifecycle_state = 'active' AND name_released_at IS NULL;
            END IF;
        END $softnames$;
        COMMENT ON INDEX public.ux_character_base_active_name_ci IS
            'Active characters reserve names ignoring case; deleted characters and characters of soft-deleted accounts (name_released_at set) do not. Restore must not reclaim a reused name.';
        """);
}
