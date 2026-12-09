namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// TITLE-REWARDS (W65, the admin np2b o2): the Title Expert's Title Rewards ledger. A row is written when a title is
    /// earned in play (the grant statement's own RETURNING rows, see TitleRewardPolicy.EligibilityInsertSql);
    /// <c>claimed_at</c> stays NULL until the reward is paid. Only rows here pay, so titles held before this
    /// migration, and every GM/editor/VIP/item grant, never pay. Award key: 'once', or the ISO week (UTC) of a
    /// ranking win ('wYYYY-WW'). Undo: Development/title-rewards-2026-12-04/sql/30-migration-261-title-reward-claims-undo.sql
    /// (drop the table and this schema_migrations row before an older dll starts; it refuses a newer history).
    /// </summary>
    private static PostgresSchemaMigration CreateTitleRewardClaims() => new(
        "20261204_261_title_reward_claims",
        "Title Expert title rewards: in-play eligibility and claims",
        """
        CREATE TABLE public.character_title_reward_claims (
            character_id integer NOT NULL REFERENCES public.character_base(id) ON DELETE CASCADE,
            title_id integer NOT NULL,
            award_key text NOT NULL,
            earned_at timestamptz NOT NULL DEFAULT transaction_timestamp(),
            earned_by text NOT NULL,
            claimed_at timestamptz NULL,
            reward jsonb NULL,
            CONSTRAINT character_title_reward_claims_pkey PRIMARY KEY (character_id, title_id, award_key),
            CONSTRAINT ck_character_title_reward_claims_key
                CHECK (award_key = 'once' OR award_key ~ '^w[0-9]{4}-[0-9]{2}$'),
            CONSTRAINT ck_character_title_reward_claims_paid
                CHECK ((claimed_at IS NULL) = (reward IS NULL))
        );

        CREATE INDEX ix_character_title_reward_claims_open
            ON public.character_title_reward_claims (character_id)
            WHERE claimed_at IS NULL;

        COMMENT ON TABLE public.character_title_reward_claims IS
            'W65 title rewards: one row per title earned in play from the release on (award_key once, or the ISO week of a ranking win). claimed_at/reward are set when the Title Expert pays it. Rows are only written by the game server grant paths.';
        """);
}
