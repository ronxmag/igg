using Godswar.Server.Application.Awards;
using Godswar.Server.Application.Mail;
using Godswar.Server.Application.Rates;
using Godswar.Server.Application.Realms;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Infrastructure.Awards;
using Godswar.Server.Infrastructure.EventsNpc;
using Godswar.Server.Infrastructure.Mail;
using Npgsql;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// MAIL-PARCEL step B: mail.letters is a catalog rate seeded 0; /mail parses as documented; text is cleaned to the
/// GM-panel channel's 7-bit set without '|'. The Postgres part (PRIVATE rig database godswar_mailparcel* only, connection
/// string in GODSWAR_MAIL_CHECK_DB) runs the store's rules: postage with a ledger row, self, unknown name, block,
/// unblock, 20 a day, list/read/delete, an old expired letter hidden, and MAIL-RULES (7 Dec 2026): new letters never
/// expire, at most 30 unread sent letters per account, /mail sent and /mail recall.
/// </summary>
internal static class MailLetterChecks
{
    public const string CheckName = "MAIL-PARCEL mail.letters: /mail commands and rules";
    public const string PostgresCheckName = "MAIL-PARCEL mail.letters: store rules on a rig database";
    public const string AttachmentsCheckName = "MAIL-PARCEL mail.attachments: silver and items through the post on a rig database";
    private const string ConnectionStringVariable = "GODSWAR_MAIL_CHECK_DB";
    private static readonly RealmCalendar Utc = RealmCalendar.CreateForTesting(new RealmId(1), "Etc/UTC");
    private static readonly RealmCalendar Sydney = RealmCalendar.CreateForTesting(new RealmId(1), "Australia/Sydney");
    private static readonly RealmCalendar Brisbane = RealmCalendar.CreateForTesting(new RealmId(1), "Australia/Brisbane");

    /// <summary>The mail day of a UTC realm now (the store's checks below run on a UTC day).</summary>
    private static DateTimeOffset UtcToday => MailRules.DayStartUtc(Utc, DateTimeOffset.UtcNow);

    public static Task RunAsync()
    {
        Check.True(ServerRateCatalog.Definitions.SingleOrDefault(d => d.Key == MailRules.Key) is
            { DefaultValue: 0m, MinimumValue: 0m, MaximumValue: 1m }, "mail.letters is a 0/1 catalog rate seeded 0");
        Check.True(MailCommand.Parse("/mail") is { Verb: MailVerb.List, Page: 1 }, "/mail lists page 1");
        Check.True(MailCommand.Parse("/MAIL list 3") is { Verb: MailVerb.List, Page: 3 }, "/mail list 3");
        Check.True(MailCommand.Parse("/mailbox") is null && MailCommand.Parse("hello") is null,
            "other text is not a /mail command");
        Check.True(MailCommand.Parse("/mail read 42") is { Verb: MailVerb.Read, Id: 42 }, "/mail read ID");
        Check.True(MailCommand.Parse("/mail del 7") is { Verb: MailVerb.Delete, Id: 7 }, "/mail del ID");
        Check.True(MailCommand.Parse("/mail read x") is { Verb: MailVerb.Help }, "a bad id gives the help line");
        Check.True(MailCommand.Parse("/mail send Bob|Hi there|See you at the gate") is
                { Verb: MailVerb.Send, Name: "Bob", Subject: "Hi there", Body: "See you at the gate", Silver: 0, RequestKey: null },
            "/mail send NAME|SUBJECT|TEXT (the window's older form)");
        Check.True(MailCommand.Parse("/mail send Bob|Hi|Text|2500|k17a9") is
                { Verb: MailVerb.Send, Silver: 2500, RequestKey: "k17a9" } &&
            MailCommand.Parse("/mail draft Bob|Hi|Text|0|k2") is { Verb: MailVerb.Draft, Silver: 0, RequestKey: "k2" },
            "the window's NAME|SUBJECT|TEXT|SILVER|KEY for Send and Parcel (draft)");
        Check.True(MailCommand.Parse("/mail send Bob|Hi|Text|-5|k1") is { Verb: MailVerb.Help } &&
                   MailCommand.Parse("/mail send Bob|Hi|Text|5|bad key") is { Verb: MailVerb.Help } &&
                   MailCommand.Parse("/mail draft Bob;Hi;Text") is { Verb: MailVerb.Help },
            "a bad silver amount or key, or a typed draft, is refused");
        Check.True(MailRules.SilverFee(0) == 0 && MailRules.SilverFee(1) == 1 && MailRules.SilverFee(100) == 1 &&
                   MailRules.SilverFee(101) == 2 && MailRules.SilverFee(MailRules.MaxSilver) == MailRules.MaxSilver / 100,
            "the fee is 1% of the silver sent, rounded up");
        Check.True(ServerRateCatalog.Definitions.SingleOrDefault(d => d.Key == MailRules.AttachmentsKey) is
            { DefaultValue: 0m, MinimumValue: 0m, MaximumValue: 1m }, "mail.attachments is a 0/1 catalog rate seeded 0");
        Check.True(MailCommand.Parse("/mail send Bob|Hi") is { Verb: MailVerb.Help }, "send without text is help");
        Check.True(MailCommand.Parse("/mail send Bob;Hi;See you; soon") is
                { Verb: MailVerb.Send, Name: "Bob", Subject: "Hi", Body: "See you; soon" },
            "typed in chat: /mail send NAME;SUBJECT;TEXT (the chat box eats '|')");
        Check.True(MailCommand.Parse("/mail block Eve") is { Verb: MailVerb.Block, Name: "Eve" } &&
                   MailCommand.Parse("/mail unblock Eve") is { Verb: MailVerb.Unblock, Name: "Eve" } &&
                   MailCommand.Parse("/mail blocks") is { Verb: MailVerb.Blocks }, "block, unblock, blocks");
        Check.True(MailCommand.Parse("/mail block #12") is { Verb: MailVerb.Block, Id: 12 } &&
                   MailCommand.Parse("/mail block #x") is { Verb: MailVerb.Help }, "/mail block #ID blocks a letter's sender");
        // MAIL-RULES: the Sent list and recall.
        Check.True(MailCommand.Parse("/mail sent") is { Verb: MailVerb.Sent, Page: 1 } &&
                   MailCommand.Parse("/mail sent 3") is { Verb: MailVerb.Sent, Page: 3 } &&
                   MailCommand.Parse("/mail send Bob;Hi;Text") is { Verb: MailVerb.Send },
            "/mail sent [page] is the Sent list and does not swallow /mail send");
        Check.True(MailCommand.Parse("/mail recall 5") is { Verb: MailVerb.Recall, Id: 5 } &&
                   MailCommand.Parse("/mail recall #6") is { Verb: MailVerb.Recall, Id: 6 } &&
                   MailCommand.Parse("/mail recall x") is { Verb: MailVerb.Help }, "/mail recall ID");
        Check.True(MailRules.OutboxCap == 30 && MailRules.KeepYears == 100 &&
                   ServerRateCatalog.Definitions.Single(d => d.Key == MailRules.Key).Description.Contains("never expire",
                       StringComparison.Ordinal), "letters never expire; 30 unread sent letters per account (switch text says so)");
        Check.True(MailRules.Out("a|b\r\nc", 40) == "a b  c", "text read back from the database is cleaned again");
        Check.True(MailRules.Clean("aéb\nc|d", 40) == "a b c d", "text is cleaned to printable ASCII");
        Check.True(MailRules.Clean(new string('x', 500), MailRules.MaxBodyLength).Length == MailRules.MaxBodyLength,
            "text is cut to its limit");
        // mp2 o2: the 20-a-day limit resets at midnight in the server's time zone (the realm calendar), not UTC.
        var lateEvening = new DateTimeOffset(2026, 12, 5, 13, 30, 0, TimeSpan.Zero);   // 00:30 on 6 Dec in Sydney (AEDT)
        Check.True(MailRules.DayStartUtc(Utc, lateEvening) == new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero),
            "on a UTC server the mail day starts at 00:00 UTC");
        Check.True(MailRules.DayStartUtc(Sydney, lateEvening) == new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero),
            "on a Sydney server the mail day starts at Sydney midnight (13:00 UTC in summer, UTC+11)");
        Check.True(MailRules.DayStartUtc(Brisbane, lateEvening) == new DateTimeOffset(2026, 12, 4, 14, 0, 0, TimeSpan.Zero),
            "on a Brisbane server (UTC+10, no daylight saving) it is still 5 Dec, which began 14:00 UTC on the 4th");
        Check.True(MailRules.DayStartUtc(Sydney, new DateTimeOffset(2026, 7, 1, 13, 30, 0, TimeSpan.Zero)) ==
                   new DateTimeOffset(2026, 6, 30, 14, 0, 0, TimeSpan.Zero),
            "in Sydney's winter (UTC+10) the boundary moves to 14:00 UTC");
        return Task.CompletedTask;
    }

    public static async Task RunPostgresAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new CheckSkippedException($"{PostgresCheckName} ({ConnectionStringVariable} is not set)");
        }

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var database = Convert.ToString(await dataSource.CreateCommand("SELECT current_database();").ExecuteScalarAsync()) ?? "";
        if (!database.StartsWith("godswar_mailparcel", StringComparison.Ordinal))
        {
            throw new CheckSkippedException($"{PostgresCheckName} needs the private godswar_mailparcel rig database; got '{database}'");
        }

        async Task Exec(string sql)
        {
            await using var command = dataSource.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<long> Scalar(string sql) => Convert.ToInt64(await dataSource.CreateCommand(sql).ExecuteScalarAsync());

        // Two active characters of different accounts; the sender gets 1,000 silver (rig only).
        var pair = new List<(int Id, int Account, string Name)>();
        await using (var command = dataSource.CreateCommand("""
            SELECT DISTINCT ON (account_id) id, account_id, name FROM public.character_base
            WHERE lifecycle_state = 'active' AND name_released_at IS NULL ORDER BY account_id, id LIMIT 2;
            """))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) pair.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2)));
        }

        Check.True(pair.Count == 2, "the rig database has two characters on two accounts");
        var (a, b) = (pair[0], pair[1]);
        var cleanup = $"DELETE FROM public.mail_letters WHERE recipient_character_id IN ({a.Id},{b.Id}) OR sender_character_id IN ({a.Id},{b.Id});" +
                      $"DELETE FROM public.mail_blocks WHERE character_id IN ({a.Id},{b.Id});";
        await Exec(cleanup);
        var savedMoney = await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {a.Id};");
        await Exec($"UPDATE public.character_base SET \"Money\" = 1000 WHERE id = {a.Id};");
        MailStore.UseDataSource(dataSource, enabled: true);
        try
        {
            var sent = await MailStore.SendAsync(a.Account, a.Id, a.Name, b.Name.ToUpperInvariant(), "Hello", "First letter", UtcToday, default);
            Check.True(sent is { Status: MailSendStatus.Sent, SilverAfter: 900, SentToday: 1 } && sent.RecipientId == b.Id,
                "a letter is sent (name in any case) and costs 100 silver");
            Check.True(await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {a.Id};") == 900,
                "the postage left the sender's row");
            Check.True(await Scalar($"SELECT count(*) FROM public.character_currency_ledger WHERE character_id = {a.Id} AND reason_code = 'player_mail' AND delta = -100 AND balance_after = 900;") >= 1,
                "the postage has a currency ledger row");
            Check.True((await MailStore.SendAsync(a.Account, a.Id, a.Name, a.Name, "x", "y", UtcToday, default)).Status == MailSendStatus.Self,
                "no letter to yourself");
            Check.True((await MailStore.SendAsync(a.Account, a.Id, a.Name, "NoSuchName_zz", "x", "y", UtcToday, default)).Status == MailSendStatus.NoRecipient,
                "an unknown name is refused");

            Check.True(await MailStore.SetBlockAsync(b.Id, a.Name, block: true, default) == a.Name, "the recipient blocks the sender");
            Check.True((await MailStore.SendAsync(a.Account, a.Id, a.Name, b.Name, "x", "y", UtcToday, default)).Status == MailSendStatus.Blocked,
                "a blocked sender is refused and pays nothing");
            Check.True((await MailStore.BlocksAsync(b.Id, default)).SequenceEqual([a.Name]), "the block list shows the name");
            await MailStore.SetBlockAsync(b.Id, a.Name, block: false, default);
            var firstId = await Scalar($"SELECT min(id) FROM public.mail_letters WHERE recipient_character_id = {b.Id};");
            Check.True(await MailStore.BlockLetterSenderAsync(b.Id, firstId, default) == a.Name &&
                       await MailStore.BlockLetterSenderAsync(a.Id, firstId, default) is null,
                "Block on a letter blocks its sender by id; only the recipient can do it");
            Check.True(await MailStore.SetBlockAsync(b.Id, a.Name.ToLowerInvariant(), block: false, default) == a.Name,
                "unblock by name removes it again");
            var refused = false;
            try
            {
                await Exec($"INSERT INTO public.mail_letters (recipient_character_id, sender_name, subject, body, expires_at) " +
                           $"VALUES ({b.Id}, 'GM', 'a|b', 'x', now() + interval '1 day');");
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.CheckViolation)
            {
                refused = true;
            }

            Check.True(refused, "the database refuses a '|' in a letter (it would split the window's reply line)");
            Check.True((await MailStore.SendAsync(a.Account, a.Id, a.Name, b.Name, "Again", "Second", UtcToday, default)).Status == MailSendStatus.Sent,
                "after unblock the letter goes");

            await Exec($"INSERT INTO public.mail_letters (recipient_character_id, sender_character_id, sender_name, subject, body, expires_at) " +
                       $"SELECT {b.Id}, {a.Id}, 'filler', 'f' || g, 'f', now() + interval '30 days' FROM generate_series(1, 18) g;");
            Check.True((await MailStore.SendAsync(a.Account, a.Id, a.Name, b.Name, "x", "y", UtcToday, default)).Status == MailSendStatus.DailyLimit,
                "the 21st letter of the day is refused");
            Check.True(await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {a.Id};") == 800,
                "refused letters cost nothing (two sent = 200)");

            await Exec($"INSERT INTO public.mail_letters (recipient_character_id, sender_character_id, sender_name, subject, body, created_at, expires_at) " +
                       $"VALUES ({b.Id}, NULL, 'GM', 'Old', 'gone', now() - interval '31 days', now() - interval '1 day');");
            var page = await MailStore.ListAsync(b.Id, 1, default);
            Check.True(page is { Total: 20, Unread: 20, Page: 1 } && page.Letters.Count == MailRules.PageSize &&
                       page.Letters[0].Id > page.Letters[1].Id, "the inbox lists 20 kept letters, newest first, 8 a page");
            Check.True(await Scalar($"SELECT count(*) FROM public.mail_letters WHERE recipient_character_id = {b.Id} AND deleted_by = 'expiry';") == 1,
                "an expired letter is hidden and marked deleted by expiry");
            var first = await Scalar($"SELECT min(id) FROM public.mail_letters WHERE recipient_character_id = {b.Id} AND subject = 'Hello';");
            Check.True(await MailStore.ReadAsync(b.Id, first, default) is { Body: "First letter", Read: true },
                "reading shows the text");
            Check.True(await MailStore.ReadAsync(a.Id, first, default) is null, "another character cannot read it");
            Check.True(await MailStore.UnreadAsync(b.Id, default) == 19, "a read letter is no longer unread");
            Check.True(await MailStore.DeleteAsync(b.Id, first, default) && !await MailStore.DeleteAsync(b.Id, first, default),
                "a letter is deleted once");
            Check.True(await MailStore.ReadAsync(b.Id, first, default) is null, "a deleted letter cannot be read");

            // The day boundary is the server's midnight: 20 letters written at 12:30 UTC on 1 Dec are "today" for a
            // UTC server at 13:30 UTC, but were written on the day before for a Sydney server (midnight = 13:00 UTC).
            await Exec($"DELETE FROM public.mail_letters WHERE sender_character_id = {a.Id};");
            await Exec($"INSERT INTO public.mail_letters (recipient_character_id, sender_character_id, sender_name, subject, body, created_at, expires_at) " +
                       $"SELECT {b.Id}, {a.Id}, 'filler', 'd' || g, 'd', '2026-12-01 12:30:00+00', now() + interval '30 days' FROM generate_series(1, 20) g;");
            var at = new DateTimeOffset(2026, 12, 1, 13, 30, 0, TimeSpan.Zero);
            var utcDay = await MailStore.SendAsync(a.Account, a.Id, a.Name, b.Name, "x", "y", MailRules.DayStartUtc(Utc, at), default);
            Check.True(utcDay is { Status: MailSendStatus.DailyLimit, SentToday: 20 },
                "a UTC server counts the 12:30 UTC letters as today: the 21st is refused");
            var sydneyDay = await MailStore.SendAsync(a.Account, a.Id, a.Name, b.Name, "x", "y", MailRules.DayStartUtc(Sydney, at), default);
            Check.True(sydneyDay is { Status: MailSendStatus.Sent, SentToday: 1 },
                "a Sydney server started a new day at 13:00 UTC: the same letter goes");

            // MAIL-RULES: never expire; 30 unread sent letters per account; the Sent list; recall.
            Check.True(await Scalar($"SELECT count(*) FROM public.mail_letters WHERE id = {sydneyDay.LetterId} AND expires_at > now() + interval '99 years';") == 1,
                "a new letter never expires (100 years ahead)");
            await Exec($"DELETE FROM public.mail_letters WHERE sender_character_id = {a.Id};");
            await Exec($"INSERT INTO public.mail_letters (recipient_character_id, sender_character_id, sender_name, subject, body, created_at, expires_at) " +
                       $"SELECT {b.Id}, {a.Id}, 'filler', 'o' || g, 'o', '2026-12-01 12:30:00+00', now() + interval '100 years' FROM generate_series(1, 30) g;");
            var full = await MailStore.SendAsync(a.Account, a.Id, a.Name, b.Name, "x", "y", UtcToday, default);
            Check.True(full is { Status: MailSendStatus.OutboxFull, Waiting: 30 } &&
                       await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {a.Id};") == 1000 - 300,
                "the 31st unread sent letter of an account is refused and costs nothing");
            var sentList = await MailStore.SentAsync(a.Account, 1, default);
            Check.True(sentList is { Waiting: 30, Page: 1 } && sentList.Letters.Count == MailRules.PageSize &&
                       sentList.Letters[0].Id > sentList.Letters[1].Id && sentList.Letters[0].RecipientName == b.Name,
                "the Sent list shows the account's 30 waiting letters, newest first, 8 a page");
            var readOne = await Scalar($"SELECT min(id) FROM public.mail_letters WHERE sender_character_id = {a.Id};");
            await MailStore.ReadAsync(b.Id, readOne, default);
            Check.True(await MailStore.RecallAsync(a.Account, readOne, default) == MailRecallStatus.NotWaiting,
                "a letter the recipient has read cannot be recalled (it is theirs)");
            var after = await MailStore.SendAsync(a.Account, a.Id, a.Name, b.Name, "x", "y", UtcToday, default);
            Check.True(after is { Status: MailSendStatus.Sent, Waiting: 30 }, "once one is read, the account may send again");
            var recallId = await Scalar($"SELECT max(id) FROM public.mail_letters WHERE sender_character_id = {a.Id} AND subject = 'o5';");
            Check.True(await MailStore.RecallAsync(b.Account, recallId, default) == MailRecallStatus.NotWaiting,
                "another account cannot recall it");
            Check.True(await MailStore.RecallAsync(a.Account, recallId, default) == MailRecallStatus.Recalled &&
                       await Scalar($"SELECT count(*) FROM public.mail_letters WHERE id = {recallId} AND deleted_by = 'recall' AND returned_at IS NOT NULL;") == 1 &&
                       await MailStore.ReadAsync(b.Id, recallId, default) is null &&
                       (await MailStore.SentAsync(a.Account, 1, default))!.Waiting == 29,
                "the sender recalls an unread letter: it leaves the recipient's mailbox and the slot frees");
            Check.True(await MailStore.RecallAsync(a.Account, recallId, default) == MailRecallStatus.NotWaiting,
                "a letter is recalled once");
            await Exec($"UPDATE public.mail_letters SET deleted_at = now(), deleted_by = 'player' WHERE sender_character_id = {a.Id} AND subject = 'o6';");
            Check.True((await MailStore.SentAsync(a.Account, 1, default))!.Waiting == 28,
                "a letter the recipient deleted unread (nothing waiting) no longer counts");
        }
        finally
        {
            MailStore.UseDataSource(dataSource, enabled: false);
            await Exec(cleanup);
            await Exec($"UPDATE public.character_base SET \"Money\" = {savedMoney} WHERE id = {a.Id};");
        }
    }

    /// <summary>
    /// Step C on the private rig database: silver and an item go in one letter (postage + 1% fee + silver, the row moves
    /// to location 5 and stays the sender's), a repeated request key is charged once, the fence refuses a changed or a
    /// time-limited row, the recipient collects both at the Prize Chest draw (row into the bag, silver with a ledger row),
    /// an uncollected parcel past its expiry (only letters from before MAIL-RULES) comes back to the sender, a posted row with no chest row is adopted, and
    /// the inventory reconciliation (ledger vs rows) does not move for either character.
    /// </summary>
    public static async Task RunAttachmentsPostgresAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new CheckSkippedException($"{AttachmentsCheckName} ({ConnectionStringVariable} is not set)");
        }

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var database = Convert.ToString(await dataSource.CreateCommand("SELECT current_database();").ExecuteScalarAsync()) ?? "";
        if (!database.StartsWith("godswar_mailparcel", StringComparison.Ordinal))
        {
            throw new CheckSkippedException($"{AttachmentsCheckName} needs the private godswar_mailparcel rig database; got '{database}'");
        }

        async Task Exec(string sql)
        {
            await using var command = dataSource.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<long> Scalar(string sql) => Convert.ToInt64(await dataSource.CreateCommand(sql).ExecuteScalarAsync());

        var pair = new List<(int Id, int Account, string Name)>();
        await using (var command = dataSource.CreateCommand("""
            SELECT DISTINCT ON (account_id) id, account_id, name FROM public.character_base
            WHERE lifecycle_state = 'active' AND name_released_at IS NULL ORDER BY account_id, id LIMIT 2;
            """))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) pair.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2)));
        }

        Check.True(pair.Count == 2, "the rig database has two characters on two accounts");
        var (a, b) = (pair[0], pair[1]);
        var ids = $"{a.Id},{b.Id}";
        var created = new List<long>();
        var savedA = await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {a.Id};");
        var savedB = await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {b.Id};");
        var cleanup = $"DELETE FROM public.prize_chest_entries WHERE character_id IN ({ids}) AND (source LIKE 'mail%');" +
                      $"DELETE FROM public.mail_letters WHERE recipient_character_id IN ({ids}) OR sender_character_id IN ({ids});";
        await Exec(cleanup);
        await Exec($"UPDATE public.character_base SET \"Money\" = 100000 WHERE id = {a.Id};");

        async Task<long> NewItem(int owner, short stack)
        {
            var id = await Scalar($"""
                INSERT INTO public.character_items (user_id, item_location, slot_index, prop_id, item_quality, item_grade, bound, stack)
                SELECT {owner}, 1, cell, 4001, 1, 1, 0, {stack}
                FROM generate_series(0, 23) cell
                WHERE NOT EXISTS (SELECT 1 FROM public.character_items t WHERE t.user_id = {owner} AND t.item_location = 1 AND t.slot_index = cell)
                ORDER BY cell LIMIT 1 RETURNING id;
                """);
            created.Add(id);
            return id;
        }

        async Task<MailParcelItem> Placed(long id)
        {
            var slot = (int)await Scalar($"SELECT slot_index FROM public.character_items WHERE id = {id};");
            var probe = await MailStore.ProbeParcelItemAsync(a.Id, slot, default);
            Check.True(probe is not null && probe.InstanceId == id, $"the clerk's probe reads row {id}");
            return new MailParcelItem(id, slot, probe!.ItemId, probe.Stack, probe.Fingerprint);
        }

        async Task<long> Mismatches(int character) => await Scalar($"""
            WITH h AS (
              SELECT item_instance_id, 0::bigint AS rev, item_state FROM public.character_inventory_baseline_items WHERE character_id = {character}
              UNION ALL SELECT item_instance_id, inventory_revision, after_state FROM public.character_inventory_ledger WHERE character_id = {character}),
            latest AS (SELECT DISTINCT ON (item_instance_id) item_instance_id, item_state FROM h ORDER BY item_instance_id, rev DESC),
            k AS (SELECT item_instance_id FROM latest UNION SELECT id FROM public.character_items WHERE user_id = {character})
            , kept AS (SELECT item_instance_id FROM k WHERE item_instance_id <> ALL (ARRAY[{string.Join(',', created.Append(0))}]::bigint[]))
            SELECT count(*) FILTER (WHERE public.canonical_character_item_state_v3(latest.item_state) IS DISTINCT FROM
                CASE WHEN ci.id IS NULL THEN NULL::jsonb ELSE public.canonical_character_item_state_v3(to_jsonb(ci)) END)
            FROM kept k LEFT JOIN latest ON latest.item_instance_id = k.item_instance_id
            LEFT JOIN public.character_items ci ON ci.user_id = {character} AND ci.id = k.item_instance_id
            """);

        // One posted row's ledger story: the latest state its owner's ledger holds is the row as it is, and the other
        // character's latest state for it (if any) is "gone".
        async Task<bool> LedgerMatches(long id)
        {
            var owner = (int)await Scalar($"SELECT user_id FROM public.character_items WHERE id = {id};");
            var other = owner == a.Id ? b.Id : a.Id;
            return await Scalar($"""
                SELECT count(*) FROM (
                  SELECT DISTINCT ON (character_id) character_id, after_state FROM public.character_inventory_ledger
                  WHERE item_instance_id = {id} ORDER BY character_id, inventory_revision DESC) last
                WHERE (last.character_id = {owner} AND public.canonical_character_item_state_v3(last.after_state) IS NOT DISTINCT FROM
                       (SELECT public.canonical_character_item_state_v3(to_jsonb(ci)) FROM public.character_items ci WHERE ci.id = {id}))
                   OR (last.character_id = {other} AND last.after_state IS NULL)
                """) == await Scalar($"SELECT count(DISTINCT character_id) FROM public.character_inventory_ledger WHERE item_instance_id = {id};") &&
                   await Scalar($"SELECT count(*) FROM public.character_inventory_ledger WHERE item_instance_id = {id} AND character_id = {owner};") > 0;
        }

        async Task<PrizeChestDraw> Draw(int character, long entry)
        {
            await using var connection = await dataSource.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var lockRow = new NpgsqlCommand($"SELECT 1 FROM public.character_base WHERE id = {character} FOR UPDATE",
                             connection, transaction))
            {
                await lockRow.ExecuteNonQueryAsync();
            }

            var tx = new EventsNpcTransaction(connection, transaction, character, DateOnly.FromDateTime(DateTime.UtcNow), default);
            var draw = await LoginAwardLedger.DrawPrizeChestAsync(tx, entry);
            await transaction.CommitAsync();
            return draw;
        }

        MailStore.UseDataSource(dataSource, enabled: true);
        try
        {
            var first = await NewItem(a.Id, 3);
            var item = await Placed(first);
            // The test's own rows (inserted without ledger history) are left out of the totals and followed one by one.
            var baseA = await Mismatches(a.Id);
            var baseB = await Mismatches(b.Id);

            var request = new MailSendRequest(a.Account, a.Id, a.Name, b.Name, "Parcel", "A sword for you", UtcToday, 1000, "chk1", [item]);
            var sent = await MailStore.SendAsync(request, default);
            Check.True(sent is { Status: MailSendStatus.Sent, SilverAfter: 100000 - 100 - 10 - 1000 },
                "silver and an item go in one letter: postage 100 + 1% fee 10 + 1,000 silver");
            Check.True(await Scalar($"SELECT count(*) FROM public.character_items WHERE id = {first} AND user_id = {a.Id} AND item_location = 5;") == 1,
                "the posted row is at location 5, still the sender's");
            Check.True(await Scalar($"SELECT count(*) FROM public.character_inventory_ledger WHERE character_id = {a.Id} AND item_instance_id = {first} AND mutation_kind = 'move';") == 1,
                "the sender's inventory ledger has the move to the post");
            Check.True((await MailStore.SendAsync(request, default)) is { Status: MailSendStatus.Duplicate } &&
                       await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {a.Id};") == 98890,
                "a repeated Send (same request key) is answered as sent and charged once");
            Check.True((await MailStore.SendAsync(request with { Silver = 5000, Items = [] }, default)).Status ==
                       MailSendStatus.KeyReused &&
                       await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {a.Id};") == 98890 &&
                       await MailStore.RequestKeyUsedAsync(a.Id, "chk1", default) &&
                       !await MailStore.RequestKeyUsedAsync(a.Id, "chk9", default),
                "a key reused for a different letter is refused, never answered as sent, and a draft can see it is used");
            var attached = await MailStore.AttachmentsAsync(b.Id, sent.LetterId, default);
            Check.True(attached is { Items: 1, Silver: 1000, WaitingItems: 1, WaitingSilver: 1000 }, "the recipient sees the attachments waiting");

            var second = await NewItem(a.Id, 2);
            var stale = await Placed(second);
            await Exec($"UPDATE public.character_items SET item_exp = item_exp + 1 WHERE id = {second};");
            Check.True((await MailStore.SendAsync(request with { RequestKey = "chk2", Items = [stale] }, default)).Status ==
                       MailSendStatus.ItemChanged, "a row changed in place since it was placed is refused (the fence)");
            await Exec($"UPDATE public.character_items SET expires_at = now() + interval '1 day' WHERE id = {second};");
            var timed = await Placed(second);
            Check.True(timed.Fingerprint.Length > 0 &&
                       (await MailStore.ProbeParcelItemAsync(a.Id, timed.KitBagSlot, default))!.TimeLimited &&
                       (await MailStore.SendAsync(request with { RequestKey = "chk3", Items = [timed] }, default)).Status ==
                       MailSendStatus.ItemRefused, "a time-limited row is refused at the clerk and at Send");
            Check.True(await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {a.Id};") == 98890,
                "refused parcels cost nothing");

            var entries = new List<long>();
            await using (var command = dataSource.CreateCommand($"SELECT id FROM public.prize_chest_entries WHERE mail_letter_id = {sent.LetterId} ORDER BY id"))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync()) entries.Add(reader.GetInt64(0));
            }

            var moneyB = await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {b.Id};");
            foreach (var entry in entries) await Draw(b.Id, entry);
            Check.True(await Scalar($"SELECT count(*) FROM public.character_items WHERE id = {first} AND user_id = {b.Id} AND item_location = 1;") == 1,
                "the recipient's Prize Chest draw moves the very row into their bag");
            Check.True(await Scalar($"SELECT \"Money\" FROM public.character_base WHERE id = {b.Id};") == moneyB + 1000 &&
                       await Scalar($"SELECT count(*) FROM public.character_currency_ledger WHERE character_id = {b.Id} AND reason_code = 'player_mail' AND delta = 1000;") >= 1,
                "the mail silver is paid with a currency ledger row");
            Check.True(await Mismatches(a.Id) == baseA && await Mismatches(b.Id) == baseB && await LedgerMatches(first),
                "the inventory ledger follows the row (sender: move, delete; recipient: add) and nothing else moves");

            // MAIL-RULES: the sender recalls an unread letter that carries silver; the silver goes back to their chest.
            var recallSilver = await MailStore.SendAsync(request with { RequestKey = "chk7", Silver = 50, Items = [] }, default);
            Check.True(recallSilver.Status == MailSendStatus.Sent &&
                       await MailStore.RecallAsync(a.Account, recallSilver.LetterId, default) == MailRecallStatus.Recalled &&
                       await Scalar($"SELECT count(*) FROM public.prize_chest_entries e JOIN public.mail_letters l ON l.id = e.mail_letter_id " +
                                    $"WHERE e.source = 'mail-return:{recallSilver.LetterId}' AND e.character_id = {a.Id} AND e.kind = 'silver' " +
                                    $"AND e.quantity = 50 AND e.claimed_at IS NULL AND l.kind = 'returned' AND l.subject LIKE 'Recalled:%';") == 1,
                "a recalled letter's silver waits in the sender's Prize Chest under a 'Recalled' letter");
            await Exec($"DELETE FROM public.prize_chest_entries WHERE source = 'mail-return:{recallSilver.LetterId}';" +
                       $"DELETE FROM public.mail_letters WHERE recipient_character_id = {a.Id} AND kind = 'returned' AND subject LIKE 'Recalled:%';");

            // Back to the sender: a parcel whose letter was dated past the old 30 days (the sweep keeps that branch).
            await Exec($"UPDATE public.character_items SET expires_at = NULL WHERE id = {second};");
            var back = await Placed(second);
            var late = await MailStore.SendAsync(request with { RequestKey = "chk4", Silver = 0, Items = [back] }, default);
            Check.True(late.Status == MailSendStatus.Sent, "a second parcel is sent");
            await Exec($"UPDATE public.mail_letters SET created_at = now() - interval '31 days', expires_at = now() - interval '1 day' WHERE id = {late.LetterId};");
            var sweep = await MailStore.SweepAsync(default);
            Check.True(sweep.Returned >= 1 &&
                       await Scalar($"SELECT count(*) FROM public.mail_letters WHERE recipient_character_id = {a.Id} AND kind = 'returned';") == 1 &&
                       await Scalar($"SELECT count(*) FROM public.prize_chest_entries WHERE item_instance_id = {second} AND character_id = {a.Id} AND claimed_at IS NULL;") == 1,
                "an uncollected parcel past 30 days comes back: a returned letter, the chest row in the sender's chest");
            var returnedEntry = await Scalar($"SELECT id FROM public.prize_chest_entries WHERE item_instance_id = {second} AND claimed_at IS NULL;");
            await Draw(a.Id, returnedEntry);
            Check.True(await Scalar($"SELECT count(*) FROM public.character_items WHERE id = {second} AND user_id = {a.Id} AND item_location = 1;") == 1,
                "the sender collects the returned item into the bag");

            // A posted row with no chest row (a GM removed it) is adopted back to its owner.
            var third = await NewItem(a.Id, 1);
            var lost = await MailStore.SendAsync(request with { RequestKey = "chk5", Silver = 0, Items = [await Placed(third)] }, default);
            await Exec($"DELETE FROM public.prize_chest_entries WHERE mail_letter_id = {lost.LetterId};");
            var adopted = await MailStore.SweepAsync(default);
            Check.True(adopted.Orphans == 1 &&
                       await Scalar($"SELECT count(*) FROM public.prize_chest_entries WHERE item_instance_id = {third} AND character_id = {a.Id} AND claimed_at IS NULL;") == 1,
                "a posted row with no chest row gets one in its owner's chest");
            await Draw(a.Id, await Scalar($"SELECT id FROM public.prize_chest_entries WHERE item_instance_id = {third} AND claimed_at IS NULL;"));
            Check.True(await Mismatches(a.Id) == baseA && await Mismatches(b.Id) == baseB && await LedgerMatches(second) &&
                       await LedgerMatches(third), "the inventory ledger follows returned and adopted rows too");

            // A waiting parcel whose row is gone (deleted: the key becomes NULL) is closed by the sweep, not shown for ever.
            var fourth = await NewItem(a.Id, 1);
            var gone = await MailStore.SendAsync(request with { RequestKey = "chk6", Silver = 0, Items = [await Placed(fourth)] }, default);
            var goneEntry = await Scalar($"SELECT id FROM public.prize_chest_entries WHERE mail_letter_id = {gone.LetterId} AND kind = 'mail_item';");
            await Exec($"DELETE FROM public.character_items WHERE id = {fourth};");
            var closed = await MailStore.SweepAsync(default);
            Check.True(gone.Status == MailSendStatus.Sent && closed.Closed >= 1 &&
                       await Scalar($"SELECT count(*) FROM public.prize_chest_entries WHERE id = {goneEntry} AND item_instance_id IS NULL AND claimed_at IS NOT NULL;") == 1,
                "deleting a posted row keeps its chest row (key set NULL) and the sweep closes it");
            await Exec($"DELETE FROM public.prize_chest_entries WHERE id = {goneEntry};");
        }
        finally
        {
            MailStore.UseDataSource(dataSource, enabled: false);
            await Exec(cleanup);
            if (created.Count > 0)
            {
                await Exec($"DELETE FROM public.prize_chest_entries WHERE item_instance_id IN ({string.Join(',', created)});");
                await Exec($"DELETE FROM public.character_items WHERE id IN ({string.Join(',', created)});");
            }

            await Exec($"UPDATE public.character_base SET \"Money\" = {savedA} WHERE id = {a.Id};");
            await Exec($"UPDATE public.character_base SET \"Money\" = {savedB} WHERE id = {b.Id};");
        }
    }
}
