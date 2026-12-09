using System.Globalization;
using System.Text;
using Godswar.Server.Application.Npc;
using Godswar.Server.Application.Rates;
using Godswar.Server.Application.Realms;

namespace Godswar.Server.Application.Mail;

/// <summary>
/// MAIL-PARCEL step B (mail plan 2026-12-04 phase 1; the admin np3b = o1): player letters. Anyone may write to anyone, either
/// faction, from level 30; 100 silver postage per letter; at most 20 letters a day; a player can block a sender.
/// MAIL-RULES (the admin, 7 Dec 2026): letters never expire (a retired player still finds them a year later), and each ACCOUNT
/// may have at most <see cref="OutboxCap"/> sent letters still unread ("waiting"); the sender frees one with /mail recall. Players use the Mail window (client Mail.lua) or type <c>/mail</c>; both reach
/// <see cref="MailCommand"/> through the player command path, and the window gets its answers back as "mail|..." lines
/// over the GM-panel text channel (as More stats does).
/// Switch mail.letters, seeded 0 (off): every /mail command answers "mail|off".
/// </summary>
internal static class MailRules
{
    public const string Key = "mail.letters";
    public const int SendLevel = 30;
    public const int Postage = 100;
    public const int LettersPerDay = 20;
    // MAIL-RULES: letters never expire. expires_at stays NOT NULL (and its CHECK), set 100 years ahead (migration 265
    // lifted the letters kept before). The old window shows a days-left number: it gets DaysLeftShown.
    public const int KeepYears = 100;
    public const int DaysLeftShown = 999;
    public const int OutboxCap = 30;             // unread sent letters per account (recall one to send more)
    public const int MailboxSize = 50;
    public const int MaxNameLength = 16;
    public const int MaxSubjectLength = 40;
    public const int MaxBodyLength = 400;
    public const int PageSize = 8;

    // Step C (mail plan phases 2 and 3b): silver and item attachments, behind their own switch.
    public const string AttachmentsKey = "mail.attachments";
    public const int MaxItems = 4;               // the Parcel Clerk's four boxes
    public const int MaxSilver = 10_000_000;     // silver in one letter (the admin may change it)
    public const int FeePercent = 1;             // + 1% of the silver sent, rounded up
    public const int MaxRequestKeyLength = 24;

    /// <summary>
    /// The start (UTC instant) of the mail day that holds <paramref name="now"/>: midnight in the server's time zone,
    /// the realm calendar (public.server.time_zone_id, set on the editor's calendar page; the same day Zeus Gift and the
    /// other daily resets use). The daily letter limit counts the letters sent from this instant on (the admin mp2 o2).
    /// </summary>
    public static DateTimeOffset DayStartUtc(RealmCalendar calendar, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        return calendar.GetStartOfDay(calendar.GetDay(now));
    }

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(Key, PostmanPrizeChest.Category, "Player letters (Mail window and /mail)", "0/1",
            ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 12,
            "Game/GameClientHandler.Mail.cs, Application/Mail/MailRules.cs, Infrastructure/Mail/MailStore.cs",
            "Lets players write letters to any character from level 30: 100 silver postage, at most 20 letters a day, " +
            "letters never expire, at most 30 unread sent letters per account (/mail recall frees one), a block list. Needs the client update with the Mail window for the window; /mail works in " +
            "chat on any client. GM letters from the editor are read the same way. Takes effect at once."),
        new(AttachmentsKey, PostmanPrizeChest.Category, "Silver and items in letters (Parcel Clerk)", "0/1",
            ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 13,
            "Infrastructure/Mail/MailStore.Parcels.cs, Game/GameClientHandler.ParcelClerk.cs",
            "Lets players send silver with a letter (100 silver postage plus 1% of the silver sent) and post up to four " +
            "items through the Parcel Clerk. The recipient collects both at the Prize Chest (the Postman opens it); " +
            "the sender can recall an unread letter, and a parcel for a deleted character goes back to the sender. Needs mail.letters and the Prize Chest on, and " +
            "the client update with the Mail window. Takes effect at once."),
    ];

    public static bool On => ServerRates.Current.Absolute(Key) == 1;

    public static bool AttachmentsOn => On && ServerRates.Current.Absolute(AttachmentsKey) == 1;

    /// <summary>The fee on silver sent: 1%, rounded up (0 when no silver is sent).</summary>
    public static int SilverFee(int silver) => silver <= 0 ? 0 : (int)(((long)silver * FeePercent + 99) / 100);

    /// <summary>A Send's request key from the client: 1-24 letters or digits.</summary>
    public static bool IsRequestKey(string key) =>
        key.Length is >= 1 and <= MaxRequestKeyLength && key.All(static c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9'));

    /// <summary>Text from the database for a "mail|..." line: cleaned again, so no '|' or line break can split it.</summary>
    public static string Out(string text, int maxLength) => Clean(text, maxLength);

    /// <summary>Printable ASCII only (the GM-panel channel carries 7-bit text); '|' and line breaks become spaces.</summary>
    public static string Clean(string text, int maxLength)
    {
        var builder = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (var ch in text)
        {
            if (builder.Length >= maxLength) break;
            builder.Append(ch is >= ' ' and <= '~' && ch != '|' ? ch : ' ');
        }

        return builder.ToString().Trim();
    }
}

internal enum MailVerb
{
    None,
    List,
    Read,
    Send,
    Delete,
    Block,
    Unblock,
    Blocks,
    Help,
    Draft,
    Sent,       // MAIL-RULES: the account's unread sent letters
    Recall,     // MAIL-RULES: take back an unread sent letter
}

/// <summary>One parsed /mail command.</summary>
internal sealed record MailCommand(MailVerb Verb, long Id = 0, int Page = 1, string Name = "", string Subject = "",
    string Body = "", int Silver = 0, string? RequestKey = null)
{
    public const string Prefix = "mail|";

    /// <summary>
    /// "/mail" or "/mail list [page]", "/mail read ID", "/mail del ID", "/mail send TO;SUBJECT;TEXT" (or with '|'),
    /// "/mail block NAME" (or "#ID" for a letter's sender), "/mail unblock NAME", "/mail blocks". Null when the text is not a /mail command.
    /// </summary>
    public static MailCommand? Parse(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("/mail", StringComparison.OrdinalIgnoreCase) ||
            (trimmed.Length > 5 && trimmed[5] != ' '))
        {
            return null;
        }

        var rest = trimmed.Length > 5 ? trimmed[6..].Trim() : string.Empty;
        if (rest.Length == 0) return new MailCommand(MailVerb.List);
        var space = rest.IndexOf(' ');
        var verb = (space < 0 ? rest : rest[..space]).ToLowerInvariant();
        var argument = space < 0 ? string.Empty : rest[(space + 1)..].Trim();
        switch (verb)
        {
            case "list":
                return new MailCommand(MailVerb.List,
                    Page: int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var page) && page > 0
                        ? Math.Min(page, 99)
                        : 1);
            case "read":
            case "del":
            case "delete":
                return long.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
                    ? new MailCommand(verb == "read" ? MailVerb.Read : MailVerb.Delete, Id: id)
                    : new MailCommand(MailVerb.Help);
            case "sent":
                return new MailCommand(MailVerb.Sent,
                    Page: int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var sentPage) &&
                          sentPage > 0
                        ? Math.Min(sentPage, 99)
                        : 1);
            case "recall":
                return long.TryParse(argument.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture,
                           out var recallId) && recallId > 0
                    ? new MailCommand(MailVerb.Recall, Id: recallId)
                    : new MailCommand(MailVerb.Help);
            case "send":
            case "draft":
            {
                // The chat box eats '|' (the client's colour escape), so typed letters use ';' (name;subject;text).
                // The window sends name|subject|text|silver|key (step C: silver sent and the Send's request key).
                var piped = argument.Contains('|');
                var parts = argument.Split(piped ? '|' : ';', piped ? 5 : 3);
                if (parts.Length < 3 || (verb == "draft" && !piped)) return new MailCommand(MailVerb.Help);
                var silver = 0;
                if (parts.Length > 3 && parts[3].Trim().Length > 0 &&
                    !int.TryParse(parts[3].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out silver))
                {
                    return new MailCommand(MailVerb.Help);
                }

                var key = parts.Length > 4 && parts[4].Trim().Length > 0 ? parts[4].Trim() : null;
                if (key is not null && !MailRules.IsRequestKey(key)) return new MailCommand(MailVerb.Help);
                return new MailCommand(verb == "draft" ? MailVerb.Draft : MailVerb.Send,
                    Name: MailRules.Clean(parts[0], MailRules.MaxNameLength + 1),
                    Subject: MailRules.Clean(parts[1], MailRules.MaxSubjectLength),
                    Body: MailRules.Clean(parts[2], MailRules.MaxBodyLength),
                    Silver: silver, RequestKey: key);
            }
            case "block" when argument.StartsWith('#'):
                // The window blocks by letter (#ID): the sender's character, whatever their name is now.
                return long.TryParse(argument[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var letter) &&
                       letter > 0
                    ? new MailCommand(MailVerb.Block, Id: letter)
                    : new MailCommand(MailVerb.Help);
            case "block":
            case "unblock":
                return argument.Length == 0
                    ? new MailCommand(MailVerb.Help)
                    : new MailCommand(verb == "block" ? MailVerb.Block : MailVerb.Unblock,
                        Name: MailRules.Clean(argument, MailRules.MaxNameLength + 1));
            case "blocks":
                return new MailCommand(MailVerb.Blocks);
            default:
                return new MailCommand(MailVerb.Help);
        }
    }

    public static string HelpText =>
        Prefix + "help|/mail = your letters, /mail read ID, /mail del ID, /mail send NAME;SUBJECT;TEXT " +
        $"(level {MailRules.SendLevel}+, {MailRules.Postage} silver, {MailRules.LettersPerDay} a day), " +
        "/mail sent, /mail recall ID, /mail block NAME, /mail unblock NAME, /mail blocks";
}
