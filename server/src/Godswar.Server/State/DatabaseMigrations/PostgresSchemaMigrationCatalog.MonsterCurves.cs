namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    // MONSTER-CURVES (the admin 25 Nov, monster workbench; Development/editor-overhaul-2026-11-25/MONSTERS-SPEC.md, build step 1).
    // One hot multiplier curve per (map, group, stat): group = all | normal | elite | boss | island1..island8,
    // stat = hp | attack | defence | ratings, points = JSON [[level, percent], ...] (1-16 points, level 1-200, percent
    // 10-500, linear between points, flat outside them). The game server reads it at start, every 10 s when it changed and
    // on POST /monsters/reload (Infrastructure/WorldContent/MonsterCurveRuntime.cs). An empty table changes nothing.
    // Schema only: no rows are written here (the W21 slider -> flat-curve copy is a separate data step, shipped with the
    // editor that hides the sliders).
    // Undo: DROP TABLE public.monster_curves; DELETE FROM public.schema_migrations WHERE migration_id = '20261125_246_monster_curves';
    private static PostgresSchemaMigration CreateMonsterCurves() => new(
        "20261125_246_monster_curves",
        "Store hot per-map monster stat curves (HP, attack, defence, ratings by level)",
        """
        CREATE TABLE IF NOT EXISTS public.monster_curves (
            map_id smallint NOT NULL CHECK (map_id BETWEEN 0 AND 255),
            grp varchar(16) NOT NULL CHECK (grp IN ('all', 'normal', 'elite', 'boss', 'island1', 'island2', 'island3',
                'island4', 'island5', 'island6', 'island7', 'island8')),
            stat varchar(16) NOT NULL CHECK (stat IN ('hp', 'attack', 'defence', 'ratings')),
            points jsonb NOT NULL CHECK (jsonb_typeof(points) = 'array'
                AND jsonb_array_length(points) BETWEEN 1 AND 16
                AND NOT jsonb_path_exists(points, 'strict $[*] ? (@.type() != "array")')
                AND NOT jsonb_path_exists(points, 'strict $[*] ? (@.size() != 2)')
                AND NOT jsonb_path_exists(points, 'strict $[*] ? (@[0].type() != "number" || @[1].type() != "number")')
                AND NOT jsonb_path_exists(points, 'strict $[*] ? (@[0] < 1 || @[0] > 200 || @[1] < 10 || @[1] > 500)')),
            note text NOT NULL DEFAULT '',
            updated_at timestamp with time zone NOT NULL DEFAULT now(),
            updated_by varchar(64) NOT NULL DEFAULT '',
            PRIMARY KEY (map_id, grp, stat)
        );

        COMMENT ON TABLE public.monster_curves IS
            'MONSTER-CURVES: hot per-map monster stat multipliers by level (100 = unchanged). The game server reloads it (10 s poll, or POST /monsters/reload on the management port). Explicit GM values are never scaled.';

        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'gweditor') THEN
                GRANT SELECT, INSERT, UPDATE, DELETE ON public.monster_curves TO gweditor;
            END IF;
        END $$;
        """);
}
