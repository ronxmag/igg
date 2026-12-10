namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// SAFE-ZONES-DB (the admin 8 Dec 2026, request L: safe zones editable on the editor's Map hub). Two tables the server
    /// re-reads every 15 s (Infrastructure/Rates/PvpSafeZoneRuntime.cs):
    ///   * pvp_safe_areas: the PvP safe rectangles (client orientation: x1 &lt; x2, z2 &lt; z1; attribute NULL or 2 = both
    ///     factions, 0 = Sparta only, 1 = Athens only), seeded with exactly the 16 compiled rows
    ///     (MapTemplateSeeds.SafeAreas = the client's AddressConfig.ini SafeArea rows = public.map_safe_areas);
    ///   * pvp_arrival_safe_points: the arrival circles (radius NULL = the pvp.arrival_safe_radius rate), seeded with
    ///     exactly the 11 compiled points (FactionPvpZones.ArrivalPoints; Troy = TroyEvent.ArrivalX/Z 137, -159).
    /// A table with no rows keeps the compiled values. map_safe_areas stays the untouched mirror of the client file.
    /// Seeds are ON CONFLICT DO NOTHING (idempotent; an edited row is never reset). The editor role gweditor gets
    /// read/write rights. Migration ids must be an exact prefix of the catalogue, so an older dll refuses this database
    /// until the undo below has run.
    /// Undo (the server goes back to the compiled safe zones; editor edits are lost):
    ///   DROP TABLE IF EXISTS public.pvp_arrival_safe_points, public.pvp_safe_areas;
    ///   DELETE FROM public.schema_migrations WHERE migration_id = '20261208_266_pvp_safe_zones';
    /// </summary>
    private static PostgresSchemaMigration CreatePvpSafeZones() => new(
        "20261208_266_pvp_safe_zones",
        "PvP safe rectangles and arrival circles read from the database (editable in the editor)",
        """
        CREATE TABLE IF NOT EXISTS public.pvp_safe_areas (
            map_id smallint NOT NULL CHECK (map_id BETWEEN 0 AND 255),
            area_index smallint NOT NULL CHECK (area_index BETWEEN 1 AND 999),
            x1 real NOT NULL,
            z1 real NOT NULL,
            x2 real NOT NULL,
            z2 real NOT NULL,
            attribute smallint CHECK (attribute IS NULL OR attribute BETWEEN 0 AND 2),
            enabled boolean NOT NULL DEFAULT true,
            note text NOT NULL DEFAULT '' CHECK (char_length(note) <= 500),
            updated_at timestamp with time zone NOT NULL DEFAULT now(),
            updated_by text NOT NULL DEFAULT 'migration',
            PRIMARY KEY (map_id, area_index),
            CONSTRAINT ck_pvp_safe_areas_box CHECK (
                x1 < x2 AND z2 < z1 AND x1 >= -256 AND x2 <= 256 AND z2 >= -256 AND z1 <= 256)
        );

        INSERT INTO public.pvp_safe_areas (map_id, area_index, x1, z1, x2, z2, attribute, note)
        VALUES
            (6, 1, -58.8, 47, -26.4, 16.4, 2, 'client safe area'),
            (7, 1, 82, 86, 142, 53, 2, 'client safe area'),
            (8, 1, 43, 6, 97, -36, 2, 'client safe area'),
            (9, 1, -2.6, 25, 51, 17, 2, 'client safe area'),
            (9, 2, 11, 76, 40, 52, 2, 'client safe area'),
            (9, 3, -19, 153, 66, 70, 2, 'client safe area'),
            (9, 4, -61, 142, -35, 83, 2, 'client safe area'),
            (9, 5, -61, 141, 110, 82, 2, 'client safe area'),
            (9, 6, -2, 55, 51, 17, 2, 'client safe area'),
            (10, 1, 147, 175, 195, 128, 2, 'client safe area'),
            (38, 1, -19, 195, 16, 159, 2, 'client safe area'),
            (38, 2, -13.6, -171, 17, -203, 2, 'client safe area'),
            (42, 1, -250, 250, 100, -250, 2, 'client safe area'),
            (42, 2, -250, 60, 250, -250, 2, 'client safe area'),
            (68, 1, 205, -200, 225, -219, 2, 'client safe area'),
            (68, 2, -221, 224, -203, 206, 2, 'client safe area')
        ON CONFLICT (map_id, area_index) DO NOTHING;

        CREATE TABLE IF NOT EXISTS public.pvp_arrival_safe_points (
            map_id smallint NOT NULL CHECK (map_id BETWEEN 0 AND 255),
            point_index smallint NOT NULL CHECK (point_index BETWEEN 1 AND 999),
            pos_x real NOT NULL CHECK (pos_x BETWEEN -256 AND 256),
            pos_z real NOT NULL CHECK (pos_z BETWEEN -256 AND 256),
            radius real CHECK (radius IS NULL OR radius BETWEEN 0 AND 40),
            enabled boolean NOT NULL DEFAULT true,
            note text NOT NULL DEFAULT '' CHECK (char_length(note) <= 500),
            updated_at timestamp with time zone NOT NULL DEFAULT now(),
            updated_by text NOT NULL DEFAULT 'migration',
            PRIMARY KEY (map_id, point_index)
        );

        INSERT INTO public.pvp_arrival_safe_points (map_id, point_index, pos_x, pos_z, note)
        VALUES
            (34, 1, 216, -220, 'Ni Mini Valley transporter arrival'),
            (34, 2, 136, -4, 'Ni Mini Valley transporter arrival'),
            (44, 1, 137, -159, 'Troy beach arrival'),
            (29, 1, -196, 44, 'Cursed Zone arrival and revive'),
            (29, 2, -167, 125, 'Cursed Zone hop landing'),
            (29, 3, -130, 50, 'Cursed Zone hop landing'),
            (29, 4, -50, 169, 'Cursed Zone hop landing'),
            (29, 5, 60, 140, 'Cursed Zone hop landing'),
            (29, 6, 180, 150, 'Cursed Zone hop landing'),
            (24, 1, -194, -45, 'Cursed Zone arrival'),
            (28, 1, -194, -45, 'Cursed Zone arrival')
        ON CONFLICT (map_id, point_index) DO NOTHING;

        COMMENT ON TABLE public.pvp_safe_areas IS
            'SAFE-ZONES-DB: PvP safe rectangles the game server enforces (re-read every 15 s). x1 < x2, z2 < z1; attribute NULL/2 = both factions, 0 = Sparta, 1 = Athens. No rows = the compiled client rectangles. Seeded from the client file (map_safe_areas); the client still prints its own Enter/Exit safe area lines from that file.';
        COMMENT ON TABLE public.pvp_arrival_safe_points IS
            'SAFE-ZONES-DB: PvP safe circles round arrival points (re-read every 15 s). radius NULL = the pvp.arrival_safe_radius rate. No rows = the compiled points.';

        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'gweditor') THEN
                GRANT SELECT, INSERT, UPDATE, DELETE ON public.pvp_safe_areas, public.pvp_arrival_safe_points TO gweditor;
            END IF;
        END $$;
        """);
}
