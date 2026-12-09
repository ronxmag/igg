namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// MULTILOGIN-POLICY (the admin 26 Nov, ml1): run rewards are per character, so two characters of one account can be
    /// paid in the same Atlantis or Wonderland run when account.multi_login = 1.
    /// </summary>
    /// <remarks>
    /// Drops the four extra "one row per ACCOUNT per run" unique keys. Every table keeps its per-character primary key
    /// (and every foreign key points at those), so a character still claims once per run, island or boss:
    /// atlantis_completion_reward_members (world_instance_id, account_id),
    /// wonderland_chest_claims and wonderland_title_members (world_instance_id, island_number, account_id),
    /// wonderland_boss_loot_claims (world_instance_id, boss_object_id, account_id).
    /// With account.multi_login = 0 the game code still admits one character per account per run, and the roster
    /// contracts still require distinct accounts, so nothing else changes. Found by column set, not name, so it is a
    /// no-op where a key is already gone. Undo: Development/multilogin-policy-2026-11-26/sql/.
    /// </remarks>
    private static PostgresSchemaMigration
        CreateRunRewardsPerCharacter() => new(
        "20261127_258_run_rewards_per_character",
        "Drop the per-account unique keys of the Atlantis and Wonderland run reward ledgers",
        """
        DO $$
        DECLARE
            target record;
            dropped integer := 0;
        BEGIN
            FOR target IN
                SELECT t.relname AS table_name, c.conname
                FROM pg_constraint c
                JOIN pg_class t ON t.oid = c.conrelid
                JOIN pg_namespace n ON n.oid = t.relnamespace
                WHERE n.nspname = 'public'
                  AND c.contype = 'u'
                  AND (t.relname::text, (
                        SELECT array_agg(a.attname::text ORDER BY a.attname::text COLLATE "C")
                        FROM unnest(c.conkey) AS k(attnum)
                        JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = k.attnum)) IN (
                      ('atlantis_completion_reward_members', ARRAY['account_id', 'world_instance_id']),
                      ('wonderland_chest_claims', ARRAY['account_id', 'island_number', 'world_instance_id']),
                      ('wonderland_title_members', ARRAY['account_id', 'island_number', 'world_instance_id']),
                      ('wonderland_boss_loot_claims', ARRAY['account_id', 'boss_object_id', 'world_instance_id']))
            LOOP
                EXECUTE format('ALTER TABLE public.%I DROP CONSTRAINT %I', target.table_name, target.conname);
                dropped := dropped + 1;
            END LOOP;
            RAISE NOTICE 'run_rewards_per_character: dropped % per-account unique key(s) (4 on a database that had them)', dropped;
        END
        $$;
        """);
}
