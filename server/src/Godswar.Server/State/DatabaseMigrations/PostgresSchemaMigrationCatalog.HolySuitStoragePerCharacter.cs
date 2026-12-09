namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    // MULTICHAR mc3 (the admin, W42): the Holy Box daily EXP storage quota is ONE PER CHARACTER, not shared by the account.
    // holy_suit_daily_exp_storage was keyed (account_id, realm_id, usage_day). This adds character_id, gives every
    // existing row to the account's character in that realm (its single active character; with several active ones,
    // which live never had, the first made; with none, the account's first character there of any state), drops rows
    // of accounts with no character in the realm (they could never store EXP), and re-keys the table
    // (character_id, realm_id, usage_day). account_id stays (NOT NULL, FK) for the account tools and audit.
    // Guarded and idempotent: a second run finds the column and the new key and changes nothing.
    // Undo (only while every account has at most one character with rows; per-character quotas cannot be merged back
    // without choosing a value):
    //   DROP INDEX IF EXISTS public.ix_holy_suit_daily_exp_storage_account;
    //   ALTER TABLE public.holy_suit_daily_exp_storage DROP CONSTRAINT pk_holy_suit_daily_exp_storage,
    //     ADD CONSTRAINT pk_holy_suit_daily_exp_storage PRIMARY KEY (account_id, realm_id, usage_day),
    //     DROP COLUMN character_id;
    //   DELETE FROM public.schema_migrations WHERE migration_id = '20261126_256_holy_suit_storage_per_character';
    private static PostgresSchemaMigration CreateHolySuitStoragePerCharacter() => new(
        "20261126_256_holy_suit_storage_per_character",
        "Holy Box daily EXP storage per character instead of per account",
        """
        ALTER TABLE public.holy_suit_daily_exp_storage
            ADD COLUMN IF NOT EXISTS character_id integer;

        UPDATE public.holy_suit_daily_exp_storage usage
        SET character_id = COALESCE(
            (SELECT cb.id
             FROM public.character_base cb
             WHERE cb.account_id = usage.account_id
               AND cb.server_id = usage.realm_id
               AND cb.lifecycle_state = 'active'
             ORDER BY cb."Register_time", cb.id
             LIMIT 1),
            (SELECT cb.id
             FROM public.character_base cb
             WHERE cb.account_id = usage.account_id
               AND cb.server_id = usage.realm_id
             ORDER BY cb."Register_time", cb.id
             LIMIT 1))
        WHERE usage.character_id IS NULL;

        DELETE FROM public.holy_suit_daily_exp_storage
        WHERE character_id IS NULL;

        ALTER TABLE public.holy_suit_daily_exp_storage
            ALTER COLUMN character_id SET NOT NULL;

        DO $holy_storage_character_key$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conname = 'fk_holy_suit_daily_exp_storage_character'
            ) THEN
                ALTER TABLE public.holy_suit_daily_exp_storage
                    ADD CONSTRAINT fk_holy_suit_daily_exp_storage_character
                        FOREIGN KEY (character_id)
                        REFERENCES public.character_base (id)
                        ON DELETE CASCADE;
            END IF;

            IF NOT EXISTS (
                SELECT 1
                FROM pg_constraint c
                JOIN pg_attribute a
                  ON a.attrelid = c.conrelid
                 AND a.attnum = c.conkey[1]
                WHERE c.conname = 'pk_holy_suit_daily_exp_storage'
                  AND a.attname = 'character_id'
            ) THEN
                ALTER TABLE public.holy_suit_daily_exp_storage
                    DROP CONSTRAINT pk_holy_suit_daily_exp_storage;
                ALTER TABLE public.holy_suit_daily_exp_storage
                    ADD CONSTRAINT pk_holy_suit_daily_exp_storage
                        PRIMARY KEY (character_id, realm_id, usage_day);
            END IF;
        END
        $holy_storage_character_key$;

        -- The old key's index started with account_id and served the account FK (ON DELETE CASCADE, account tools).
        CREATE INDEX IF NOT EXISTS ix_holy_suit_daily_exp_storage_account
            ON public.holy_suit_daily_exp_storage (account_id);

        COMMENT ON COLUMN public.holy_suit_daily_exp_storage.character_id IS
            'MULTICHAR mc3: the character whose daily Holy Box EXP quota this row counts (one quota per character).';
        COMMENT ON TABLE public.holy_suit_daily_exp_storage IS
            'Holy Box daily EXP storage per character and realm-local day (migration 256; was per account).';
        """);
}
