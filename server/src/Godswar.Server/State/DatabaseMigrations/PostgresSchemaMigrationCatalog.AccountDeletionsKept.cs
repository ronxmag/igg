namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    // NODELETE (the admin 26 Nov: "online editor should keep old character and not auto delete but allow manual delete"):
    // an account soft-deleted in the editor is kept until someone deletes it by hand (editor "Delete permanently").
    // The editor now writes purge_after = 'infinity'; this data step does the same for the rows that already exist, so
    // gw-account-purge (its timer is disabled in the same release; the script stays for manual use) never finds one due.
    // Guarded and idempotent: touches only rows with a finite purge_after. No schema change.
    // Undo (puts the old 30-day dates back; only if the purge timer should take them again):
    //   UPDATE public.account_deletions SET purge_after = deleted_at + interval '30 days' WHERE purge_after = 'infinity';
    //   DELETE FROM public.schema_migrations WHERE migration_id = '20261126_255_account_deletions_kept';
    // RELEASE ORDER: 254 (multi-character, agent/server-multi-character) must reach a database BEFORE or WITH 255. The
    // runner needs the applied history to be an exact ascending prefix of the catalog, so once 255 is applied a later
    // 254 can never be added (renumber that one above 255 instead if it ships later).
    // A pre-255 binary runs fine with 'infinity' rows (nothing in the server reads purge_after), but it refuses to start
    // while 255 is in schema_migrations: delete that row (the UPDATE is optional) before a rollback.
    private static PostgresSchemaMigration CreateAccountDeletionsKept() => new(
        "20261126_255_account_deletions_kept",
        "Soft-deleted accounts are kept until deleted by hand (account_deletions.purge_after = infinity)",
        """
        DO $kept$
        BEGIN
            IF to_regclass('public.account_deletions') IS NOT NULL THEN
                UPDATE public.account_deletions SET purge_after = 'infinity'
                WHERE purge_after <> 'infinity';
                COMMENT ON COLUMN public.account_deletions.purge_after IS
                    'NODELETE (255): infinity = kept until deleted by hand in the editor. A finite date is only purged by a manual run of gw-account-purge.';
            END IF;
        END $kept$;
        """);
}
