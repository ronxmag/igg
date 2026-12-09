namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    // MULTICHAR (the admin 26 Nov: "also allow multiple characters under one account"): character_slot was pinned to 0 by
    // migration 031 (SingleCharacterV1). The 2.51 role list (10002) carries 4 records and a longer list handler at most
    // 16 (2048-byte frame), so slots are 0..15. How many an account may use is the hot rate pair
    // account.character_slots / account.character_slots_client_max (Application/Characters/CharacterSlotLimits.cs).
    // The unique active (account_id, server_id, character_slot) index from 031/realms already guards each slot.
    // Every existing row is slot 0, so this never fails on data.
    // Undo: ALTER TABLE public.character_base DROP CONSTRAINT ck_character_base_character_slot, ADD CONSTRAINT
    //   ck_character_base_character_slot CHECK (character_slot = 0)  (only while no row uses slot > 0);
    //   DELETE FROM public.schema_migrations WHERE migration_id = '20261126_254_multi_character_slots';
    private static PostgresSchemaMigration CreateMultiCharacterSlots() => new(
        "20261126_254_multi_character_slots",
        "Allow character slots 0..15 per account and realm",
        """
        ALTER TABLE public.character_base
            DROP CONSTRAINT IF EXISTS ck_character_base_character_slot;
        ALTER TABLE public.character_base
            ADD CONSTRAINT ck_character_base_character_slot
                CHECK (character_slot BETWEEN 0 AND 15);

        COMMENT ON COLUMN public.character_base.character_slot IS
            'MULTICHAR: 0..15, the lowest free slot of the account in its realm at creation; the limit is the rates account.character_slots and account.character_slots_client_max.';
        """);
}
