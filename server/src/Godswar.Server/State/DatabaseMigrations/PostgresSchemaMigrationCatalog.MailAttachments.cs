namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// MAIL-PARCEL step C (mail plan 2026-12-04 phases 2 and 3b): silver and item attachments.
    /// <list type="bullet">
    /// <item><c>character_items</c> location 5 = "in the post": a posted item instance keeps its row (sockets, forge
    /// level, quality) and stays owned by the SENDER until the recipient collects it at the Prize Chest, so a return
    /// (expiry, recipient deleted) never moves a row between characters.</item>
    /// <item><c>mail_letters</c>: <c>silver</c> sent, the client's <c>request_key</c> (a resent Send is recognised and
    /// charged once), <c>returned_at</c>, and kind <c>returned</c> (a parcel coming back to its sender).</item>
    /// <item><c>prize_chest_entries</c>: <c>mail_letter_id</c>, and kind <c>mail_item</c> with
    /// <c>item_instance_id</c>, the posted row. An older dll does not know the kind and never pays it (its draw only
    /// grants kind item), so a posted item can never be copied.</item>
    /// </list>
    /// Undo (before an older dll starts; run BEFORE the 262 undo, this migration's keys point at mail_letters):
    /// Development/mail-parcel-2026-12-05/sql/30-migration-264-mail-attachments-undo.sql.
    /// </summary>
    private static PostgresSchemaMigration CreateMailAttachments() => new(
        "20261205_264_mail_attachments",
        "Player mail: silver and item attachments (location 5, in the post)",
        """
        ALTER TABLE public.character_items
            DROP CONSTRAINT ck_character_items_location,
            DROP CONSTRAINT ck_character_items_location_slot_domain,
            ADD CONSTRAINT ck_character_items_location CHECK (item_location IN (0, 1, 2, 3, 5)),
            ADD CONSTRAINT ck_character_items_location_slot_domain CHECK (
                (item_location = 0 AND slot_index BETWEEN 0 AND 23)
                OR (item_location = 1 AND slot_index BETWEEN 0 AND 32767)
                OR (item_location = 2 AND slot_index BETWEEN -32768 AND -1)
                OR (item_location = 3 AND slot_index BETWEEN 0 AND 359)
                OR (item_location = 5 AND slot_index BETWEEN 0 AND 32767));

        ALTER TABLE public.mail_letters
            ADD COLUMN silver integer NOT NULL DEFAULT 0,
            ADD COLUMN request_key varchar(24) NULL,
            ADD COLUMN returned_at timestamptz NULL,
            DROP CONSTRAINT ck_mail_letters_kind,
            ADD CONSTRAINT ck_mail_letters_kind CHECK (kind IN ('player', 'gm', 'system', 'returned')),
            ADD CONSTRAINT ck_mail_letters_silver CHECK (silver BETWEEN 0 AND 1000000000),
            ADD CONSTRAINT ck_mail_letters_request_key CHECK (request_key IS NULL OR request_key ~ '^[A-Za-z0-9]{1,24}$');
        CREATE UNIQUE INDEX ux_mail_letters_request
            ON public.mail_letters (sender_character_id, request_key)
            WHERE request_key IS NOT NULL;

        ALTER TABLE public.prize_chest_entries
            ADD COLUMN mail_letter_id bigint NULL REFERENCES public.mail_letters(id) ON DELETE SET NULL,
            ADD COLUMN item_instance_id bigint NULL REFERENCES public.character_items(id) ON DELETE SET NULL,
            DROP CONSTRAINT prize_chest_entries_kind_check,
            DROP CONSTRAINT ck_prize_chest_entry_kind,
            DROP CONSTRAINT ck_prize_chest_entry_quantity,
            ADD CONSTRAINT prize_chest_entries_kind_check
                CHECK (kind IN ('item', 'silver', 'gold', 'binding_gold', 'mail_item')),
            ADD CONSTRAINT ck_prize_chest_entry_kind CHECK ((kind IN ('item', 'mail_item')) = (item_id IS NOT NULL)),
            ADD CONSTRAINT ck_prize_chest_entry_instance CHECK (kind = 'mail_item' OR item_instance_id IS NULL),
            ADD CONSTRAINT ck_prize_chest_entry_quantity CHECK (
                (kind IN ('item', 'mail_item') AND quantity <= 99)
                OR (kind = 'silver' AND quantity <= 1000000000)
                OR (kind = 'gold' AND quantity <= 1000000)
                OR (kind = 'binding_gold' AND quantity <= 10000000));
        CREATE UNIQUE INDEX ux_prize_chest_entries_instance_waiting
            ON public.prize_chest_entries (item_instance_id)
            WHERE item_instance_id IS NOT NULL AND claimed_at IS NULL;
        -- The key's lookup on every character_items delete (ON DELETE SET NULL) needs a full index.
        CREATE INDEX ix_prize_chest_entries_instance
            ON public.prize_chest_entries (item_instance_id);
        CREATE INDEX ix_prize_chest_entries_mail_letter
            ON public.prize_chest_entries (mail_letter_id)
            WHERE mail_letter_id IS NOT NULL;

        COMMENT ON COLUMN public.prize_chest_entries.item_instance_id IS
            'MAIL-PARCEL: kind mail_item = this character_items row (location 5, owned by its sender) moves into the bag when drawn.';
        COMMENT ON COLUMN public.mail_letters.request_key IS
            'MAIL-PARCEL: the client''s key for one Send; a repeat with the same key is answered as sent and charged once.';
        """);
}
