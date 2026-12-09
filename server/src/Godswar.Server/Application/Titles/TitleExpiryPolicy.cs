using Godswar.Server.Application.Rates;
using Godswar.Server.State;

namespace Godswar.Server.Application.Titles;

/// <summary>
/// TITLE-EXPIRY (the admin console tt1 = o1, study Development/title-rewards-2026-12-04/TIMED-TITLES.md): one expiry date
/// per timed title grant (<c>character_title_grants.expires_at</c>, migration 263), one sweep on the battlefield 30 s
/// clock for every timed title, a live title-list refresh when a title expires for an online player, and the time
/// left in the 10196 title list so the client's own "Time left: N Day" line shows it.
/// </summary>
/// <remarks>
/// <para>Timed titles: Pindus / Ni Mini (<c>battlefield.title_days</c>, stamped when won), Troy 5123 (7 days) and,
/// new, Hero of Lelantine 5112 from the Lelantine Farm round (7 days; a new win restarts the 7 days). Only grants
/// from those sources get a date; editor, GM, item and other grants of the same ids stay permanent (NULL).</para>
/// <para>Hot switch <c>title.shared_expiry</c> (default 1). 0 = the behaviour before this change: the battlefield
/// clock deletes Pindus / Ni Mini titles by <c>granted_at</c>, Troy only when its page is opened, 5112 is permanent
/// and never renewed, every title is sent as permanent, and nothing is refreshed for online players.</para>
/// <para>Holders of 5112 when the switch is first on (release day, the admin's o1) get 7 days from then: the sweep
/// stamps every timed grant that has no date yet (5112: now + 7 days; battlefield and Troy: <c>granted_at</c> +
/// days, the old rule), so it is idempotent and also right when the switch is turned on later.</para>
/// </remarks>
internal static class TitleExpiryPolicy
{
    public const string SwitchKey = "title.shared_expiry";
    public const int LelantineDays = 7;
    public const int TroyDays = Godswar.Server.Application.Troy.TroyEvent.TitleDays;
    public const int HeroOfLelantineTitleId = PostgresGameStore.HeroOfLelantineTitleId;
    public const int TroyTitleId = Godswar.Server.Application.Troy.TroyEvent.TopGuildTitle;

    /// <summary>Client title list (10196) record state of a title with a time left (FUN_00555140 shows the line for 2 or 3).</summary>
    public const byte TimedDesignationState = 2;

    public static bool IsEnabled => ServerRates.Current.Absolute(SwitchKey) >= 1m;

    /// <summary>Days a Pindus / Ni Mini title lasts (0 = permanent), as the battlefield clock reads it.</summary>
    public static int BattlefieldDays() =>
        (int)Math.Clamp(ServerRates.Current.Absolute(ServerRateKeys.BattlefieldTitleDays), 0, 3650);

    /// <summary>The expiries the title list may show for a character: none while the switch is off.</summary>
    public static IReadOnlyDictionary<uint, DateTimeOffset>? VisibleExpiries(GameCharacter character) =>
        IsEnabled && character.TitleExpiresAt.Count > 0 ? character.TitleExpiresAt : null;

    /// <summary>
    /// The +8 value of a timed title: minutes left, rounded UP to the unit the client prints (it divides by
    /// 43,200 / 1,440 / 60 and drops the rest, so 6 days 23 hours would read "6Day"). A fresh 7-day title reads
    /// "7Day", the last day reads hours, the last hour "&lt;1Hour". At least 1 while not expired.
    /// </summary>
    public static int MinutesLeft(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        var minutes = Math.Ceiling((expiresAt - now).TotalMinutes);
        if (minutes <= 1) return 1;
        if (minutes >= int.MaxValue / 2) return int.MaxValue / 2;
        var exact = (long)minutes;
        var unit = exact > 1440 ? 1440L : exact > 60 ? 60L : 1L;
        var rounded = (exact + unit - 1) / unit * unit;
        // Never round up into a bigger unit than the real time left: 29 days 1 minute reads "30Day", not "1Month".
        return (int)(exact < 43200 && rounded >= 43200 ? 43199 : rounded);
    }

    /// <summary>
    /// SQL value of a new grant's <c>expires_at</c>: <c>transaction_timestamp() + @expiry_days</c>, or NULL when
    /// <c>@expiry_days</c> is 0 (switch off, or a permanent setting).
    /// </summary>
    public const string GrantExpiresAtSql =
        "CASE WHEN @expiry_days > 0 THEN transaction_timestamp() + make_interval(days => @expiry_days) END";

    /// <summary>Stamp timed grants that have no date yet (idempotent: only NULL rows change).</summary>
    internal const string BackfillSql = """
        UPDATE public.character_title_grants SET expires_at = CASE
                WHEN granted_by IN ('battlefield-pindus', 'battlefield-nimini')
                    THEN granted_at + make_interval(days => @battlefield_days)
                WHEN granted_by = 'troy' THEN granted_at + make_interval(days => @troy_days)
                ELSE @now + make_interval(days => @lelantine_days) END
        WHERE expires_at IS NULL AND (
            (granted_by IN ('battlefield-pindus', 'battlefield-nimini') AND @battlefield_days > 0)
            OR (granted_by = 'troy' AND title_id = @troy_title)
            OR (granted_by = 'lelantine-farm' AND title_id = @lelantine_title));
        """;

    /// <summary>Remove every grant whose date has passed (the delete trigger clears a worn title in the database).</summary>
    internal const string ExpireSql = """
        DELETE FROM public.character_title_grants
        WHERE expires_at IS NOT NULL AND expires_at <= @now
        RETURNING character_id, title_id;
        """;

    // Literal text: editor/data/rate_text.json carries the same words (tests/test_help_text_unit.py).
    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(SwitchKey, "NPC services", "Timed titles: shared expiry", "0/1", ServerRateKind.Absolute,
            1m, 0m, 1m, 1m, 37, "Application/Titles/TitleExpiryPolicy.cs",
            "Timed titles. On: Pindus, Ni Mini, Troy and Hero of Lelantine titles end on a set date (a new win restarts it; Hero " +
            "of Lelantine lasts 7 days, counted for current holders from when this is first on). A check every 30 " +
            "seconds removes ended titles, also from players online, and the Title window shows the time left. " +
            "Off: the old rules (Hero of Lelantine permanent, Troy removed only when its page is opened).")
    ];
}
