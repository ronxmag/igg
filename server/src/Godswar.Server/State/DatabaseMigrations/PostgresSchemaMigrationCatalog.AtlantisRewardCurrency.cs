namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// ATLANTIS-POINTS (W64, the admin hn1b o2): an Atlantis settlement records which balance it paid. 'honor' =
    /// medusa_honor_points (every row before this migration, and every row while atlantis.pays_points is 0);
    /// 'exchange_point' = the Character window's "Point" row, retail's Hard Points. honor_before / honor_after
    /// keep their names and hold the balance the currency names.
    /// <para>
    /// ATLANTIS-TIMEOUT (W64, lead 4 Dec): the same migration relaxes ck_atlantis_completion_rewards_duration from
    /// "under 40:00" to "at most 40:00". A run that reaches its own forty-minute deadline terminalizes exactly on it
    /// (AtlantisCompletionRewardRequest already treats the bound as inclusive), so the strict check refused every
    /// timed-out settlement (SQLSTATE 23514): those runs paid nothing.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Additive / looser only: the column has a default, so an older dll's INSERT (which leaves it out) writes 'honor',
    /// which is what that dll pays, and its reads never select it. The older dll still refuses to start while
    /// schema_migrations holds this id, so the undo (Development/atlantis-points-2026-12-04/sql) deletes that row
    /// and keeps the column and its data; a re-apply is a no-op thanks to IF NOT EXISTS. The relaxed duration check is
    /// looser than before, so an older dll accepts every row and its timed-out runs settle too; the undo puts the strict
    /// check back NOT VALID (rows that ended exactly at 40:00 stay, new ones are refused again).
    /// </remarks>
    private static PostgresSchemaMigration CreateAtlantisRewardCurrency() => new(
        "20261204_260_atlantis_reward_currency",
        "Record whether an Atlantis settlement paid Honor or Points; let a run that times out at 40:00 settle",
        """
        ALTER TABLE public.atlantis_completion_rewards
            ADD COLUMN IF NOT EXISTS currency varchar(16) NOT NULL DEFAULT 'honor';
        ALTER TABLE public.atlantis_completion_reward_members
            ADD COLUMN IF NOT EXISTS currency varchar(16) NOT NULL DEFAULT 'honor';

        ALTER TABLE public.atlantis_completion_rewards
            DROP CONSTRAINT IF EXISTS ck_atlantis_completion_rewards_currency;
        ALTER TABLE public.atlantis_completion_rewards
            ADD CONSTRAINT ck_atlantis_completion_rewards_currency
                CHECK (currency IN ('honor', 'exchange_point'));
        ALTER TABLE public.atlantis_completion_reward_members
            DROP CONSTRAINT IF EXISTS ck_atlantis_completion_reward_members_currency;
        ALTER TABLE public.atlantis_completion_reward_members
            ADD CONSTRAINT ck_atlantis_completion_reward_members_currency
                CHECK (currency IN ('honor', 'exchange_point'));

        -- A run that times out ends exactly at 40:00 (24,000,000,000 ticks) and must settle.
        ALTER TABLE public.atlantis_completion_rewards
            DROP CONSTRAINT IF EXISTS ck_atlantis_completion_rewards_duration;
        ALTER TABLE public.atlantis_completion_rewards
            ADD CONSTRAINT ck_atlantis_completion_rewards_duration
                CHECK (completed_at_ticks - started_at_ticks <= 24000000000);
        """);
}
