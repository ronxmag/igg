namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// MAIL-RULES (the admin, 7 Dec 2026): "letters should not expire". New letters are written 100 years ahead
    /// (MailRules.KeepYears); this lifts every letter still kept (not deleted) the same way, so none of them is swept or
    /// hidden at 30 days. Guarded and idempotent: a letter already 100 years ahead is left alone. Letters already deleted
    /// (by a player, a GM or the old 30-day expiry) stay deleted. No schema change, so an older dll still runs with this
    /// row present only if it accepts a newer history (it does not: undo = delete this schema_migrations row; the lifted
    /// dates are harmless to it).
    /// </summary>
    private static PostgresSchemaMigration CreateMailNoExpiry() => new(
        "20261207_265_mail_no_expiry",
        "Player mail: letters never expire",
        """
        UPDATE public.mail_letters
        SET expires_at = created_at + interval '100 years'
        WHERE deleted_at IS NULL AND expires_at < created_at + interval '100 years';

        COMMENT ON TABLE public.mail_letters IS
            'MAIL-PARCEL player letters (switch mail.letters). One row per letter, owned by the recipient; never expire (MAIL-RULES 7 Dec 2026: expires_at is 100 years ahead), soft-deleted (deleted_at/deleted_by: player, gm, expiry, recall). At most 30 unread sent letters per account. Written by the game server (/mail send) and the editor (GM letters).';
        """);
}
