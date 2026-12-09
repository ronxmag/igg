namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// MAIL-PARCEL step B (mail plan 2026-12-04 phase 1, the admin np3b = o1): player letters and the per-character block
    /// list. A letter belongs to its recipient; <c>sender_character_id</c> is NULL for GM and system letters and the
    /// sender's name is kept as written. Letters are kept 30 days (<c>expires_at</c>) and soft-deleted. Silver and item
    /// attachments are not in this table yet (later steps add columns). Undo before an older dll starts:
    /// Development/mail-parcel-2026-12-05/sql/20-migration-262-mail-letters-undo.sql (backs up, drops both tables and this
    /// schema_migrations row; an older dll refuses a newer history). The editor role gweditor gets the Mail page's rights
    /// (GM letters: read, send, soft-delete, undo; blocks read only) when it exists.
    /// </summary>
    private static PostgresSchemaMigration CreateMailLetters() => new(
        "20261205_262_mail_letters",
        "Player mail: letters and block lists",
        """
        CREATE TABLE public.mail_letters (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            recipient_character_id integer NOT NULL REFERENCES public.character_base(id) ON DELETE CASCADE,
            sender_character_id integer NULL REFERENCES public.character_base(id) ON DELETE SET NULL,
            sender_name varchar(32) NOT NULL,
            kind varchar(16) NOT NULL DEFAULT 'player',
            subject varchar(40) NOT NULL,
            body varchar(400) NOT NULL,
            postage integer NOT NULL DEFAULT 0,
            created_at timestamptz NOT NULL DEFAULT transaction_timestamp(),
            expires_at timestamptz NOT NULL,
            read_at timestamptz NULL,
            deleted_at timestamptz NULL,
            deleted_by varchar(16) NULL,
            CONSTRAINT ck_mail_letters_kind CHECK (kind IN ('player', 'gm', 'system')),
            CONSTRAINT ck_mail_letters_postage CHECK (postage >= 0),
            CONSTRAINT ck_mail_letters_expiry CHECK (expires_at > created_at),
            CONSTRAINT ck_mail_letters_deleted CHECK ((deleted_at IS NULL) = (deleted_by IS NULL)),
            -- The Mail window reads letters as "mail|..." lines: no '|' and no control characters in the text.
            CONSTRAINT ck_mail_letters_text CHECK (
                sender_name !~ '[|[:cntrl:]]' AND subject !~ '[|[:cntrl:]]' AND body !~ '[|[:cntrl:]]')
        );

        CREATE INDEX ix_mail_letters_inbox
            ON public.mail_letters (recipient_character_id, id DESC)
            WHERE deleted_at IS NULL;

        CREATE INDEX ix_mail_letters_sent
            ON public.mail_letters (sender_character_id, created_at)
            WHERE sender_character_id IS NOT NULL;

        CREATE TABLE public.mail_blocks (
            character_id integer NOT NULL REFERENCES public.character_base(id) ON DELETE CASCADE,
            blocked_character_id integer NOT NULL REFERENCES public.character_base(id) ON DELETE CASCADE,
            created_at timestamptz NOT NULL DEFAULT transaction_timestamp(),
            CONSTRAINT mail_blocks_pkey PRIMARY KEY (character_id, blocked_character_id),
            CONSTRAINT ck_mail_blocks_self CHECK (character_id <> blocked_character_id)
        );

        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'gweditor') THEN
                GRANT SELECT, INSERT, UPDATE, DELETE ON public.mail_letters TO gweditor;
                GRANT SELECT ON public.mail_blocks TO gweditor;
            END IF;
        END $$;

        COMMENT ON TABLE public.mail_letters IS
            'MAIL-PARCEL player letters (switch mail.letters). One row per letter, owned by the recipient; kept 30 days (expires_at), soft-deleted (deleted_at/deleted_by: player, gm, expiry). Written by the game server (/mail send) and the editor (GM letters).';
        COMMENT ON TABLE public.mail_blocks IS
            'MAIL-PARCEL: character_id does not accept letters from blocked_character_id (/mail block).';
        """);
}
