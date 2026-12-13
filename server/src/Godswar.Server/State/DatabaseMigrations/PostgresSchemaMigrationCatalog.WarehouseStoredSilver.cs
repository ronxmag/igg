namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    private static PostgresSchemaMigration CreateWarehouseStoredSilver() =>
        new(
            "20261212_267_warehouse_stored_silver",
            "Add durable character warehouse silver storage",
            """
            ALTER TABLE public.character_base
                ADD COLUMN warehouse_silver bigint NOT NULL DEFAULT 0,
                ADD CONSTRAINT ck_character_base_warehouse_silver
                    CHECK (warehouse_silver BETWEEN 0 AND 2147483647);
            """);
}
