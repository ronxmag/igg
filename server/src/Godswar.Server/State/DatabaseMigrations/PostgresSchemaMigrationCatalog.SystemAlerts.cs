namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    // IG2 (the admin, "customisable system alert"): the admin's choices for the System alerts page. One row per alert id of
    // Application/SystemAlerts/system-alerts.json: enabled, channels (centre / board / chat; NULL = today's channels),
    // colour of the centre pop-up (NULL = the alert's own), the text of a NEW alert (NULL = the catalogue's), and the
    // filters of a new alert (item ids, kinds, rarity, attributes, maps, levels, who sees it). The row
    // 'new_alert_limits' holds the flood guard (per_minute, repeat_seconds). The game server reloads it hot
    // (Infrastructure/SystemAlerts/SystemAlertRuntime.cs: 10 s poll, or POST /system-alerts/reload on the management
    // port). AN EMPTY TABLE CHANGES NOTHING: every existing alert keeps today's behaviour and every new alert stays off.
    // Schema only: no rows are written here.
    // Undo: DROP TABLE public.system_alert_settings; DELETE FROM public.schema_migrations WHERE migration_id = '20261125_249_system_alerts';
    private static PostgresSchemaMigration CreateSystemAlertSettings() => new(
        "20261125_249_system_alerts",
        "Store the System alerts page settings (which announcements go where)",
        """
        CREATE TABLE IF NOT EXISTS public.system_alert_settings (
            alert_id varchar(48) PRIMARY KEY CHECK (alert_id ~ '^[a-z0-9_]{1,48}$'),
            enabled boolean NOT NULL,
            channels varchar(32) CHECK (channels IS NULL OR channels ~ '^(centre|board|chat)(,(centre|board|chat)){0,2}$'),
            colour varchar(8) CHECK (colour IS NULL OR colour IN ('yellow', 'red', 'green')),
            template varchar(100) CHECK (template IS NULL OR (char_length(template) BETWEEN 1 AND 100 AND template ~ '^[ -{}~]+$')),
            filters jsonb NOT NULL DEFAULT '{}'::jsonb CHECK (jsonb_typeof(filters) = 'object'),
            note text NOT NULL DEFAULT '',
            updated_at timestamp with time zone NOT NULL DEFAULT now(),
            updated_by varchar(64) NOT NULL DEFAULT ''
        );

        COMMENT ON TABLE public.system_alert_settings IS
            'IG2 System alerts: one row per alert the owner changed. No row = today''s behaviour (new alerts off). The game server reloads it (10 s poll, or POST /system-alerts/reload on the management port).';

        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'gweditor') THEN
                GRANT SELECT, INSERT, UPDATE, DELETE ON public.system_alert_settings TO gweditor;
            END IF;
        END $$;
        """);
}
