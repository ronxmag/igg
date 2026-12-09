namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    // BAGS-RETAIL (the admin 2026-11-25, console eo7 = retail): new characters start with 1 bag page (24 cells) and each
    // Parcel Stone (4103) opens one more, up to 4 pages (96 cells). Characters that exist when this runs keep all 4.
    //
    // 247 opens every bag page of every character that exists at that moment, so nobody loses a cell or an item.
    // It is a forward migration, so it runs once, at the start of the first server binary that also enforces the
    // 1-page rule: the same release step that switches new characters to 1 page. Migrations finish before the
    // login and game listeners open, so no character can be created or played in a gap between the two.
    // Guarded and idempotent: it only touches rows whose bag_num is not already 4 (a live database patched by hand
    // is a no-op), and it does nothing if the column is missing.
    // Rollback:
    //  * Straight after the release (the release tool's automatic rollback): it restores the pre-release database
    //    backup and the old binary together, so neither 247/248 nor any 1-page character exists any more. Safe.
    //  * LATER, back to an older binary while keeping today's data: first run the 248 undo (drop both
    //    character_items triggers, the character_base trigger, the two functions and the CHECK constraint), then
    //      DELETE FROM public.schema_migrations WHERE migration_id IN
    //        ('20261125_247_bags_retail_open_existing', '20261125_248_bags_retail_open_page_guard');
    //    or the old binary fails closed at start ("Migration history is ahead of this server"). The old binary
    //    ignores bag_num and shows all 4 pages to everyone.
    //  * Upgrading again after that: 247 and 248 run again. 247 gives EVERY character 4 pages, including any
    //    character created since the release with 1 page (a free upgrade, never a loss), and 248 re-adds the guard.
    private static PostgresSchemaMigration CreateBagsRetailOpenExisting() => new(
        "20261125_247_bags_retail_open_existing",
        "Open all four bag pages for every character that exists when retail bag pages start",
        """
        DO $bags$
        BEGIN
            IF EXISTS (
                SELECT 1
                FROM information_schema.columns
                WHERE table_schema = 'public'
                  AND table_name = 'character_base'
                  AND column_name = 'bag_num')
            THEN
                UPDATE public.character_base
                SET bag_num = 4
                WHERE bag_num IS DISTINCT FROM 4;
            END IF;
        END
        $bags$;
        """);

    // 248 is the database backstop for the open-cells rule (State/KitBagCapacity.cs):
    //  * a kit-bag row (item_location 1) may not sit in cells 24..95 beyond 24 x bag_num of its character
    //    (INSERT, or an UPDATE that changes the row's character, location or cell). Negative cells (parking during
    //    moves and sorts) and cells >= 96 (trade staging at 30000+) are not bag cells and pass;
    //  * bag_num stays 1..4 (CHECK) and cannot be lowered while an item sits on a page it would lock.
    // Every server picker already stays inside the open pages; a hit here is a picker that was missed, and it
    // fails that one transaction (nothing is half written). A missing character row or NULL bag_num counts as 4
    // pages here, exactly as KitBagCapacity.OpenSlotsSql / ReadOpenSlotsAsync do. Guarded: CREATE OR REPLACE / DROP IF EXISTS, and the
    // constraint is added only when absent.
    // Undo: DROP TRIGGER character_items_kitbag_open_page_insert ON public.character_items;
    //       DROP TRIGGER character_items_kitbag_open_page_update ON public.character_items;
    //       DROP TRIGGER character_base_bag_num_lower_guard ON public.character_base;
    //       DROP FUNCTION public.character_items_kitbag_open_page_guard();
    //       DROP FUNCTION public.character_base_bag_num_lower_guard();
    //       ALTER TABLE public.character_base DROP CONSTRAINT character_base_bag_num_range;
    private static PostgresSchemaMigration CreateBagsRetailOpenPageGuard() => new(
        "20261125_248_bags_retail_open_page_guard",
        "Refuse kit-bag rows on locked bag pages and keep bag_num within 1-4",
        """
        CREATE OR REPLACE FUNCTION public.character_items_kitbag_open_page_guard()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $guard$
        DECLARE
            pages integer;
        BEGIN
            SELECT LEAST(GREATEST(COALESCE(cb.bag_num, 4), 1), 4)
            INTO pages
            FROM public.character_base cb
            WHERE cb.id = NEW.user_id;
            IF NEW.slot_index >= 24 * COALESCE(pages, 4) THEN
                RAISE EXCEPTION 'kit-bag cell % of character % is on a locked bag page (% open)',
                    NEW.slot_index, NEW.user_id, COALESCE(pages, 4)
                    USING ERRCODE = 'check_violation',
                          CONSTRAINT = 'character_items_kitbag_open_page';
            END IF;
            RETURN NEW;
        END
        $guard$;

        DROP TRIGGER IF EXISTS character_items_kitbag_open_page_insert ON public.character_items;
        CREATE TRIGGER character_items_kitbag_open_page_insert
            BEFORE INSERT ON public.character_items
            FOR EACH ROW
            WHEN (NEW.item_location = 1 AND NEW.slot_index BETWEEN 24 AND 95)
            EXECUTE FUNCTION public.character_items_kitbag_open_page_guard();

        DROP TRIGGER IF EXISTS character_items_kitbag_open_page_update ON public.character_items;
        CREATE TRIGGER character_items_kitbag_open_page_update
            BEFORE UPDATE OF user_id, item_location, slot_index ON public.character_items
            FOR EACH ROW
            WHEN (NEW.item_location = 1 AND NEW.slot_index BETWEEN 24 AND 95 AND
                  (OLD.user_id, OLD.item_location, OLD.slot_index)
                      IS DISTINCT FROM (NEW.user_id, NEW.item_location, NEW.slot_index))
            EXECUTE FUNCTION public.character_items_kitbag_open_page_guard();

        CREATE OR REPLACE FUNCTION public.character_base_bag_num_lower_guard()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $lower$
        BEGIN
            IF EXISTS (
                SELECT 1
                FROM public.character_items ci
                WHERE ci.user_id = NEW.id
                  AND ci.item_location = 1
                  AND ci.slot_index BETWEEN 24 * NEW.bag_num AND 95)
            THEN
                RAISE EXCEPTION 'character % still has items on bag pages above %; empty them before closing pages',
                    NEW.id, NEW.bag_num
                    USING ERRCODE = 'check_violation',
                          CONSTRAINT = 'character_base_bag_num_lower';
            END IF;
            RETURN NEW;
        END
        $lower$;

        DROP TRIGGER IF EXISTS character_base_bag_num_lower_guard ON public.character_base;
        CREATE TRIGGER character_base_bag_num_lower_guard
            BEFORE UPDATE OF bag_num ON public.character_base
            FOR EACH ROW
            WHEN (NEW.bag_num < OLD.bag_num)
            EXECUTE FUNCTION public.character_base_bag_num_lower_guard();

        DO $range$
        BEGIN
            IF NOT EXISTS (
                SELECT 1
                FROM pg_constraint
                WHERE conname = 'character_base_bag_num_range'
                  AND conrelid = 'public.character_base'::regclass)
            THEN
                UPDATE public.character_base
                SET bag_num = LEAST(GREATEST(bag_num, 1), 4)
                WHERE bag_num NOT BETWEEN 1 AND 4;
                ALTER TABLE public.character_base
                    ADD CONSTRAINT character_base_bag_num_range CHECK (bag_num BETWEEN 1 AND 4);
            END IF;
        END
        $range$;
        """);
}
