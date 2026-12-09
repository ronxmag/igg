namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// TITLE-EXPIRY (the admin console tt1 = o1): one end date per timed title grant. NULL = permanent (every existing row;
    /// the 30 s sweep stamps timed grants while <c>title.shared_expiry</c> is on). Undo before an older dll starts:
    /// Development/title-expiry-2026-12-05/sql/20-migration-263-title-grant-expiry-undo.sql (drops the column and index
    /// and this schema_migrations row; an older dll refuses a newer history, and an older dll's renewals would leave
    /// stale dates behind).
    /// </summary>
    private static PostgresSchemaMigration CreateTitleGrantExpiry() => new(
        "20261205_263_title_grant_expiry",
        "Give timed title grants one end date so a shared sweep can remove them",
        """
        ALTER TABLE public.character_title_grants ADD COLUMN expires_at timestamptz NULL;
        COMMENT ON COLUMN public.character_title_grants.expires_at IS
            'End of a timed title (Pindus, Ni Mini, Troy, Hero of Lelantine); NULL = permanent. Removed by the shared title sweep.';
        CREATE INDEX character_title_grants_expires_at_idx ON public.character_title_grants (expires_at)
            WHERE expires_at IS NOT NULL;
        """);
}
