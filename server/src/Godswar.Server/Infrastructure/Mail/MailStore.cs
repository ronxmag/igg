using System.Data;
using Godswar.Server.Application.Mail;
using Godswar.Server.Infrastructure.Trade;
using Npgsql;

namespace Godswar.Server.Infrastructure.Mail;

internal enum MailSendStatus
{
    Sent = 0,
    Unavailable,
    CharacterMissing,
    NoRecipient,
    Self,
    Blocked,
    MailboxFull,
    DailyLimit,
    NotEnoughSilver,
    Failed,
    Duplicate,     // the request key was already sent: answered as sent, nothing charged again
    KeyReused,     // the request key was already used for a different letter (recipient, silver or items differ)
    ItemChanged,   // a posted row moved or changed since it was placed (the fence)
    ItemRefused,   // a posted row is bound, time-limited, a packed pet or a stack outside 1-99
    OutboxFull,    // MAIL-RULES: the account already has MailRules.OutboxCap unread sent letters
}

internal sealed record MailSendResult(
    MailSendStatus Status,
    long LetterId = 0,
    int RecipientId = 0,
    string RecipientName = "",
    int SilverAfter = 0,
    int SentToday = 0,
    string Detail = "",
    int Waiting = 0);   // MAIL-RULES: the account's unread sent letters

/// <summary>One posted bag row as it was when placed in a Parcel Clerk box (read from the database).</summary>
internal sealed record MailParcelItem(long InstanceId, int KitBagSlot, int ItemId, short Stack, string Fingerprint);

internal sealed record MailSendRequest(
    int AccountId,
    int SenderId,
    string SenderName,
    string RecipientName,
    string Subject,
    string Body,
    DateTimeOffset DayStartUtc,
    int Silver = 0,
    string? RequestKey = null,
    IReadOnlyList<MailParcelItem>? Items = null);

internal sealed record MailLetterRow(
    long Id,
    string SenderName,
    string Kind,
    string Subject,
    string Body,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    bool Read);

internal sealed record MailInboxPage(int Unread, int Total, int Page, IReadOnlyList<MailLetterRow> Letters);

/// <summary>MAIL-RULES: one of the account's unread sent letters (what counts toward the cap; each can be recalled).</summary>
internal sealed record MailSentRow(long Id, string RecipientName, string SenderName, string Subject,
    DateTimeOffset CreatedAt, int Items, int Silver);

internal sealed record MailSentPage(int Waiting, int Page, IReadOnlyList<MailSentRow> Letters);

internal enum MailRecallStatus
{
    Recalled = 0,
    NotWaiting,    // not this account's, already read, already recalled or returned, or no such letter
    Failed,
}

/// <summary>
/// MAIL-PARCEL step B: the only game-server writer of <c>mail_letters</c> and <c>mail_blocks</c> (migration 262).
/// Sending is ONE transaction: the sender's character row is locked, the rules are checked inside it (recipient
/// exists and is not the sender, sender not blocked, recipient's mailbox not full, 20 letters a day), the postage is
/// taken with the same economy evidence a trade writes (command_audit + command_inbox, currency ledger row at the new
/// wallet revision; <see cref="PlayerTradeStore.WriteCharacterEvidenceAsync"/>), and the letter is inserted. Any failure
/// rolls everything back. MAIL-RULES (7 Dec 2026): letters never expire (<c>expires_at</c> is 100 years ahead), and an
/// account may have at most <see cref="MailRules.OutboxCap"/> unread sent letters (<see cref="WaitingSql"/>).
/// </summary>
internal static partial class MailStore
{
    internal const string Family = "player_mail";
    private const int CommandTimeoutSeconds = 30;
    private static NpgsqlDataSource? _dataSource;

    /// <summary>
    /// MAIL-RULES: a sent letter still "waiting" (counts toward the account's cap, and its sender may recall it): a
    /// player letter, not returned or recalled, never read, and either still in the recipient's mailbox or with silver or
    /// items still waiting at the recipient's Prize Chest. Once read, the letter is the recipient's (collected or not).
    /// Needs alias <c>l</c>; a deleted-unread letter with nothing waiting no longer counts.
    /// </summary>
    internal const string WaitingSql = """
        l.kind = 'player' AND l.returned_at IS NULL AND l.read_at IS NULL AND l.sender_character_id IS NOT NULL
        AND (l.deleted_at IS NULL OR EXISTS (
            SELECT 1 FROM public.prize_chest_entries w
            WHERE w.mail_letter_id = l.id AND w.character_id = l.recipient_character_id AND w.claimed_at IS NULL))
        """;

    public static bool Enabled { get; private set; }

    public static async Task InitializeAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        try
        {
            _dataSource ??= NpgsqlDataSource.Create(connectionString);
            await using var check = _dataSource.CreateCommand(
                "SELECT to_regclass('public.mail_letters') IS NOT NULL AND to_regclass('public.mail_blocks') IS NOT NULL");
            Enabled = (bool)(await check.ExecuteScalarAsync(cancellationToken) ?? false);
            await ReadAttachmentsReadyAsync(cancellationToken);
            Console.WriteLine($"[mail] store enabled={Enabled} attachments={AttachmentsReady}");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Enabled = false;
            Console.WriteLine($"[mail] store unavailable: {error.GetType().Name}: {error.Message}");
        }
    }

    /// <summary>For checks: point the store at a database.</summary>
    internal static void UseDataSource(NpgsqlDataSource dataSource, bool enabled)
    {
        _dataSource = dataSource;
        Enabled = enabled;
        AttachmentsReady = enabled;
    }

    public static Task<MailSendResult> SendAsync(int accountId, int senderId, string senderName,
        string recipientName, string subject, string body, DateTimeOffset dayStartUtc,
        CancellationToken cancellationToken) =>
        SendAsync(new MailSendRequest(accountId, senderId, senderName, recipientName, subject, body, dayStartUtc),
            cancellationToken);

    /// <summary>
    /// One letter, with optional silver and up to four posted items (step C), in ONE transaction. Order: lock the
    /// sender; a known request key answers <see cref="MailSendStatus.Duplicate"/> with nothing charged; recipient,
    /// self, per-recipient lock, block, daily limit, mailbox; silver for postage + 1% fee + the silver sent; every
    /// item row re-read FOR UPDATE and checked against what was placed (the fence); the rows move to location 5 (still
    /// the sender's); wallet and inventory evidence; the letter; its Prize Chest rows for the recipient.
    /// </summary>
    public static async Task<MailSendResult> SendAsync(MailSendRequest request, CancellationToken cancellationToken)
    {
        if (!Enabled || _dataSource is null) return new(MailSendStatus.Unavailable);
        var items = request.Items ?? [];
        if (request.DayStartUtc == default ||
            request.Silver is < 0 or > MailRules.MaxSilver || items.Count > MailRules.MaxItems ||
            (request.RequestKey is { } key && !MailRules.IsRequestKey(key)) ||
            items.Select(static item => item.InstanceId).Distinct().Count() != items.Count)
        {
            return new(MailSendStatus.Failed);
        }

        var accountId = request.AccountId;
        var senderId = request.SenderId;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        try
        {
            if (!await PlayerTradeStore.EnsureBaselineAsync(connection, transaction, accountId, senderId, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new(MailSendStatus.CharacterMissing);
            }

            var wallet = await LockWalletAsync(connection, transaction, senderId, accountId, cancellationToken);
            if (wallet is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new(MailSendStatus.CharacterMissing);
            }

            if (request.RequestKey is { } requestKey)
            {
                await using var known = Command(connection, transaction, """
                    SELECT l.id, coalesce(c.name, ''), l.recipient_character_id,
                      (SELECT count(*)::int FROM public.mail_letters t
                        WHERE t.sender_character_id = @s AND t.kind = 'player' AND t.created_at >= @day),
                      l.silver,
                      (SELECT count(*)::int FROM public.prize_chest_entries e
                        WHERE e.mail_letter_id = l.id AND e.kind = 'mail_item')
                    FROM public.mail_letters l LEFT JOIN public.character_base c ON c.id = l.recipient_character_id
                    WHERE l.sender_character_id = @s AND l.request_key = @k
                    """);
                known.Parameters.AddWithValue("s", senderId);
                known.Parameters.AddWithValue("k", requestKey);
                known.Parameters.AddWithValue("day", request.DayStartUtc.UtcDateTime);
                await using var reader = await known.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    // A retry of the same letter is answered as sent; a key reused for another letter is refused
                    // (never reported as sent when nothing of this request moved).
                    var same = string.Equals(reader.GetString(1), request.RecipientName, StringComparison.OrdinalIgnoreCase) &&
                               reader.GetInt32(4) == request.Silver && reader.GetInt32(5) == items.Count;
                    var duplicate = new MailSendResult(same ? MailSendStatus.Duplicate : MailSendStatus.KeyReused,
                        reader.GetInt64(0), reader.GetInt32(2), reader.GetString(1), wallet.Value.Silver, reader.GetInt32(3));
                    await reader.DisposeAsync();
                    await transaction.RollbackAsync(cancellationToken);
                    return duplicate;
                }
            }

            // MAIL-RULES: at most OutboxCap unread sent letters per account. One account's sends are serialised (sender
            // row lock first, then this lock, then the recipient's; recall takes none of them), so two characters of one
            // account cannot both pass at 29.
            await using (var outboxLock = Command(connection, transaction,
                             "SELECT pg_advisory_xact_lock(hashtext('godswar.mail_outbox'), @a);"))
            {
                outboxLock.Parameters.AddWithValue("a", accountId);
                await outboxLock.ExecuteNonQueryAsync(cancellationToken);
            }

            int waiting;
            await using (var outbox = Command(connection, transaction, $"""
                SELECT count(*)::int FROM public.mail_letters l
                JOIN public.character_base s ON s.id = l.sender_character_id
                WHERE s.account_id = @a AND {WaitingSql}
                """))
            {
                outbox.Parameters.AddWithValue("a", accountId);
                waiting = (int)(await outbox.ExecuteScalarAsync(cancellationToken) ?? 0);
            }

            if (waiting >= MailRules.OutboxCap)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new(MailSendStatus.OutboxFull, Waiting: waiting);
            }

            int recipientId;
            string recipient;
            await using (var find = Command(connection, transaction, """
                SELECT id, name FROM public.character_base
                WHERE lower(name) = lower(@n) AND lifecycle_state = 'active' AND name_released_at IS NULL
                """))
            {
                find.Parameters.AddWithValue("n", request.RecipientName);
                await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    await reader.DisposeAsync();
                    await transaction.RollbackAsync(cancellationToken);
                    return new(MailSendStatus.NoRecipient);
                }

                recipientId = reader.GetInt32(0);
                recipient = reader.GetString(1);
            }

            if (recipientId == senderId)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new(MailSendStatus.Self);
            }

            // Serialise sends to one recipient so two senders cannot both see a 49-letter mailbox. The sender's row
            // lock is always taken first and nothing waits after this lock, so no cycle (no deadlock) can form.
            await using (var inboxLock = Command(connection, transaction,
                             "SELECT pg_advisory_xact_lock(hashtext('godswar.mail_inbox'), @r);"))
            {
                inboxLock.Parameters.AddWithValue("r", recipientId);
                await inboxLock.ExecuteNonQueryAsync(cancellationToken);
            }

            int sentToday, blocked, inbox;
            await using (var counts = Command(connection, transaction, """
                SELECT
                  (SELECT count(*)::int FROM public.mail_letters
                    WHERE sender_character_id = @s AND kind = 'player' AND created_at >= @day),
                  (SELECT count(*)::int FROM public.mail_blocks WHERE character_id = @r AND blocked_character_id = @s),
                  (SELECT count(*)::int FROM public.mail_letters
                    WHERE recipient_character_id = @r AND deleted_at IS NULL AND expires_at > now())
                """))
            {
                counts.Parameters.AddWithValue("s", senderId);
                counts.Parameters.AddWithValue("r", recipientId);
                counts.Parameters.AddWithValue("day", request.DayStartUtc.UtcDateTime);
                await using var reader = await counts.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                sentToday = reader.GetInt32(0);
                blocked = reader.GetInt32(1);
                inbox = reader.GetInt32(2);
            }

            var cost = (long)MailRules.Postage + MailRules.SilverFee(request.Silver) + request.Silver;
            var refusal = blocked > 0 ? MailSendStatus.Blocked
                : sentToday >= MailRules.LettersPerDay ? MailSendStatus.DailyLimit
                : inbox >= MailRules.MailboxSize ? MailSendStatus.MailboxFull
                : wallet.Value.Silver < cost ? MailSendStatus.NotEnoughSilver
                : MailSendStatus.Sent;
            if (refusal != MailSendStatus.Sent)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new(refusal, RecipientName: recipient, SentToday: sentToday);
            }

            // The fence: each posted row must still be exactly what was placed, and postable.
            var before = new Dictionary<long, string>();
            var details = new Dictionary<long, (int ItemId, short Stack, short Quality, short Grade)>();
            foreach (var item in items)
            {
                var verdict = await VerifyParcelItemAsync(connection, transaction, senderId, item, before, details,
                    cancellationToken);
                if (verdict != MailSendStatus.Sent)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new(verdict, RecipientName: recipient, SentToday: sentToday, Detail: $"row {item.InstanceId}");
                }
            }

            var entries = new List<PlayerTradeStore.InventoryEntry>();
            if (items.Count > 0)
            {
                var used = new HashSet<int>();
                await using (var posted = Command(connection, transaction,
                                 "SELECT slot_index FROM public.character_items WHERE user_id = @s AND item_location = 5 FOR UPDATE"))
                {
                    posted.Parameters.AddWithValue("s", senderId);
                    await using var reader = await posted.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken)) used.Add(reader.GetInt16(0));
                }

                var next = 0;
                foreach (var item in items)
                {
                    while (used.Contains(next)) next++;
                    if (next > short.MaxValue) throw new InvalidOperationException("No free in-the-post slot.");
                    await using var move = Command(connection, transaction, """
                        UPDATE public.character_items SET item_location = 5, slot_index = @slot, updated_at = now()
                        WHERE id = @id AND user_id = @s AND item_location = 1 AND bound = 0
                        """);
                    move.Parameters.AddWithValue("slot", (short)next);
                    move.Parameters.AddWithValue("id", item.InstanceId);
                    move.Parameters.AddWithValue("s", senderId);
                    if (await move.ExecuteNonQueryAsync(cancellationToken) != 1)
                        throw new InvalidOperationException($"Item row {item.InstanceId} did not move exactly once.");
                    used.Add(next);
                }

                var after = await ReadItemStatesAsync(connection, transaction, items.Select(static i => i.InstanceId),
                    cancellationToken);
                entries.AddRange(items.Select(item =>
                    new PlayerTradeStore.InventoryEntry(item.InstanceId, "move", before[item.InstanceId], after[item.InstanceId])));
            }

            var silverAfter = checked((int)(wallet.Value.Silver - cost));
            await PlayerTradeStore.WriteCharacterEvidenceAsync(connection, transaction, Family, Guid.NewGuid(), accountId,
                senderId, recipientId, wallet.Value, silverAfter, wallet.Value.Gold, entries, cancellationToken);

            long letterId;
            await using (var insert = Command(connection, transaction, """
                INSERT INTO public.mail_letters (recipient_character_id, sender_character_id, sender_name, kind,
                    subject, body, postage, expires_at, silver, request_key)
                VALUES (@r, @s, @name, 'player', @subject, @body, @postage,
                    transaction_timestamp() + make_interval(years => @years), @silver, @key)
                RETURNING id
                """))
            {
                insert.Parameters.AddWithValue("r", recipientId);
                insert.Parameters.AddWithValue("s", senderId);
                insert.Parameters.AddWithValue("name", request.SenderName);
                insert.Parameters.AddWithValue("subject", request.Subject);
                insert.Parameters.AddWithValue("body", request.Body);
                insert.Parameters.AddWithValue("postage", (int)(cost - request.Silver));
                insert.Parameters.AddWithValue("years", MailRules.KeepYears);
                insert.Parameters.AddWithValue("silver", request.Silver);
                insert.Parameters.AddWithValue("key", (object?)request.RequestKey ?? DBNull.Value);

                letterId = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
            }

            if (request.Silver > 0)
            {
                await InsertChestEntryAsync(connection, transaction, recipientId, "silver", null, request.Silver, 1, 1,
                    $"mail:{letterId}", letterId, null, cancellationToken);
            }

            foreach (var item in items)
            {
                var detail = details[item.InstanceId];
                await InsertChestEntryAsync(connection, transaction, recipientId, MailItemKind, detail.ItemId, detail.Stack,
                    detail.Quality, detail.Grade, $"mail:{letterId}", letterId, item.InstanceId, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new(MailSendStatus.Sent, letterId, recipientId, recipient, silverAfter, sentToday + 1,
                Waiting: waiting + 1);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.WriteLine($"[mail] send failed sender={senderId}: {error.GetType().Name}: {error.Message}");
            try { await transaction.RollbackAsync(CancellationToken.None); } catch { /* already gone */ }
            return new(MailSendStatus.Failed);
        }
    }

    /// <summary>One page of the mailbox, newest first; expired letters are marked deleted first.</summary>
    public static async Task<MailInboxPage?> ListAsync(int characterId, int page, CancellationToken cancellationToken)
    {
        if (!Enabled || _dataSource is null) return null;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using (var expire = Command(connection, null, """
            UPDATE public.mail_letters SET deleted_at = now(), deleted_by = 'expiry'
            WHERE recipient_character_id = @c AND deleted_at IS NULL AND expires_at <= now()
            """))
        {
            expire.Parameters.AddWithValue("c", characterId);
            await expire.ExecuteNonQueryAsync(cancellationToken);
        }

        int unread, total;
        await using (var counts = Command(connection, null, """
            SELECT count(*) FILTER (WHERE read_at IS NULL)::int, count(*)::int FROM public.mail_letters
            WHERE recipient_character_id = @c AND deleted_at IS NULL AND expires_at > now()
            """))
        {
            counts.Parameters.AddWithValue("c", characterId);
            await using var reader = await counts.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            unread = reader.GetInt32(0);
            total = reader.GetInt32(1);
        }

        var pages = Math.Max(1, (total + MailRules.PageSize - 1) / MailRules.PageSize);
        page = Math.Clamp(page, 1, pages);
        var letters = new List<MailLetterRow>();
        await using (var list = Command(connection, null, """
            SELECT id, sender_name, kind, subject, '' AS body, created_at, expires_at, read_at IS NOT NULL
            FROM public.mail_letters
            WHERE recipient_character_id = @c AND deleted_at IS NULL AND expires_at > now()
            ORDER BY id DESC OFFSET @offset LIMIT @limit
            """))
        {
            list.Parameters.AddWithValue("c", characterId);
            list.Parameters.AddWithValue("offset", (page - 1) * MailRules.PageSize);
            list.Parameters.AddWithValue("limit", MailRules.PageSize);
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) letters.Add(ReadLetter(reader));
        }

        return new MailInboxPage(unread, total, page, letters);
    }

    /// <summary>The letter if it is the character's and still kept; marks it read.</summary>
    public static async Task<MailLetterRow?> ReadAsync(int characterId, long letterId, CancellationToken cancellationToken)
    {
        if (!Enabled || _dataSource is null) return null;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var read = Command(connection, null, """
            UPDATE public.mail_letters SET read_at = coalesce(read_at, now())
            WHERE id = @id AND recipient_character_id = @c AND deleted_at IS NULL AND expires_at > now()
            RETURNING id, sender_name, kind, subject, body, created_at, expires_at, true
            """);
        read.Parameters.AddWithValue("id", letterId);
        read.Parameters.AddWithValue("c", characterId);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadLetter(reader) : null;
    }

    public static async Task<bool> DeleteAsync(int characterId, long letterId, CancellationToken cancellationToken)
    {
        if (!Enabled || _dataSource is null) return false;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var delete = Command(connection, null, """
            UPDATE public.mail_letters SET deleted_at = now(), deleted_by = 'player'
            WHERE id = @id AND recipient_character_id = @c AND deleted_at IS NULL
            """);
        delete.Parameters.AddWithValue("id", letterId);
        delete.Parameters.AddWithValue("c", characterId);
        return await delete.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public static async Task<int> UnreadAsync(int characterId, CancellationToken cancellationToken)
    {
        if (!Enabled || _dataSource is null) return 0;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var count = Command(connection, null, """
            SELECT count(*)::int FROM public.mail_letters
            WHERE recipient_character_id = @c AND deleted_at IS NULL AND read_at IS NULL AND expires_at > now()
            """);
        count.Parameters.AddWithValue("c", characterId);
        return (int)(await count.ExecuteScalarAsync(cancellationToken) ?? 0);
    }

    /// <summary>Block (or unblock) a character by name. Returns the name as stored, or null when there is no such character.</summary>
    public static async Task<string?> SetBlockAsync(int characterId, string name, bool block,
        CancellationToken cancellationToken)
    {
        if (!Enabled || _dataSource is null) return null;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null, block
            ? """
              WITH target AS (
                  SELECT id, name FROM public.character_base
                  WHERE lower(name) = lower(@n) AND lifecycle_state = 'active' AND name_released_at IS NULL AND id <> @c)
              , saved AS (
                  INSERT INTO public.mail_blocks (character_id, blocked_character_id)
                  SELECT @c, id FROM target ON CONFLICT DO NOTHING)
              SELECT name FROM target
              """
            : """
              DELETE FROM public.mail_blocks b USING public.character_base c
              WHERE b.character_id = @c AND c.id = b.blocked_character_id AND lower(c.name) = lower(@n)
              RETURNING c.name
              """); // any name on the list, also a deleted or renamed-away character's
        command.Parameters.AddWithValue("c", characterId);
        command.Parameters.AddWithValue("n", name);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>
    /// Block the player who sent one of this character's letters, by character id (a name may have changed hands since).
    /// Returns the sender's current name, or null when the letter is not theirs or has no player sender.
    /// </summary>
    public static async Task<string?> BlockLetterSenderAsync(int characterId, long letterId,
        CancellationToken cancellationToken)
    {
        if (!Enabled || _dataSource is null) return null;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null, """
            WITH target AS (
                SELECT c.id, c.name FROM public.mail_letters l JOIN public.character_base c ON c.id = l.sender_character_id
                WHERE l.id = @l AND l.recipient_character_id = @c AND l.kind = 'player' AND c.id <> @c)
            , saved AS (
                INSERT INTO public.mail_blocks (character_id, blocked_character_id)
                SELECT @c, id FROM target ON CONFLICT DO NOTHING)
            SELECT name FROM target
            """);
        command.Parameters.AddWithValue("c", characterId);
        command.Parameters.AddWithValue("l", letterId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public static async Task<IReadOnlyList<string>> BlocksAsync(int characterId, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        if (!Enabled || _dataSource is null) return names;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null, """
            SELECT c.name FROM public.mail_blocks b JOIN public.character_base c ON c.id = b.blocked_character_id
            WHERE b.character_id = @c ORDER BY lower(c.name) LIMIT 50
            """);
        command.Parameters.AddWithValue("c", characterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) names.Add(reader.GetString(0));
        return names;
    }

    private static MailLetterRow ReadLetter(NpgsqlDataReader reader) => new(
        reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
        reader.GetFieldValue<DateTimeOffset>(5), reader.GetFieldValue<DateTimeOffset>(6), reader.GetBoolean(7));

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql) =>
        new(sql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds };
}
