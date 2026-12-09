namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    // E4 (monster workbench, lead 25 Nov): hand edits on Atlantis / Wonderland / Medusa as a percent per monster template
    // and stat (hp | attack), 10-500, applied after the map's curve (Application/World/MonsterTemplatePercent.cs). Hot with
    // the curves. An empty table changes nothing.
    // Undo: DROP TABLE public.monster_template_percent; DELETE FROM public.schema_migrations WHERE migration_id = '20261125_253_monster_template_percent';
    private static PostgresSchemaMigration CreateMonsterTemplatePercent() => new(
        "20261125_253_monster_template_percent",
        "Store hand-edit percents per monster on the code-built maps (Atlantis, Wonderland, Medusa)",
        """
        CREATE TABLE IF NOT EXISTS public.monster_template_percent (
            map_id smallint NOT NULL CHECK (map_id BETWEEN 0 AND 255),
            template_key varchar(128) NOT NULL CHECK (btrim(template_key) <> ''),
            stat varchar(16) NOT NULL CHECK (stat IN ('hp', 'attack')),
            percent numeric(6,2) NOT NULL CHECK (percent BETWEEN 10 AND 500),
            note text NOT NULL DEFAULT '',
            updated_at timestamp with time zone NOT NULL DEFAULT now(),
            updated_by varchar(64) NOT NULL DEFAULT '',
            PRIMARY KEY (map_id, template_key, stat)
        );

        COMMENT ON TABLE public.monster_template_percent IS
            'E4: hand-edit percent per monster template on the code-built maps (100 = unchanged), applied after the map curve; reloaded with the curves.';

        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'gweditor') THEN
                GRANT SELECT, INSERT, UPDATE, DELETE ON public.monster_template_percent TO gweditor;
            END IF;
        END $$;
        """);
}
