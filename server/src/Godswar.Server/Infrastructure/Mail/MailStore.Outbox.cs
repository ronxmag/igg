namespace Godswar.Server.Infrastructure.Mail;

/// <summary>
/// MAIL-RULES (the admin, 7 Dec 2026): "letters should not expire, but each account can only have up to 30 outgoing
/// messages. They can delete old sent messages if they hit a limit." The account's waiting (unread) sent letters
/// (<see cref="WaitingSql"/>) are listed by <c>/mail sent</c> and taken back by <c>/mail recall ID</c>, which frees the
/// slot and sends any silver and items back through the Prize Chest. A letter the recipient has read is theirs.
/// </summary>
internal static partial class MailStore
{
    /// <summary>One page of the account's waiting sent letters, newest first (any character of the account).</summary>
    public static async Task<MailSentPage?> SentAsync(int accountId, int page, CancellationToken cancellationToken)
    {
        if (!Enabled || !AttachmentsReady || _dataSource is null) return null;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        int waiting;
        await using (var count = Command(connection, null, $"""
            SELECT count(*)::int FROM public.mail_letters l
            JOIN public.character_base s ON s.id = l.sender_character_id
            WHERE s.account_id = @a AND {WaitingSql}
            """))
        {
            count.Parameters.AddWithValue("a", accountId);
            waiting = (int)(await count.ExecuteScalarAsync(cancellationToken) ?? 0);
        }

        var pages = Math.Max(1, (waiting + Application.Mail.MailRules.PageSize - 1) / Application.Mail.MailRules.PageSize);
        page = Math.Clamp(page, 1, pages);
        var rows = new List<MailSentRow>();
        await using (var list = Command(connection, null, $"""
            SELECT l.id, coalesce(r.name, ''), s.name, l.subject, l.created_at,
              (SELECT count(*)::int FROM public.prize_chest_entries e
                WHERE e.mail_letter_id = l.id AND e.kind = 'mail_item' AND e.claimed_at IS NULL
                  AND e.character_id = l.recipient_character_id),
              coalesce((SELECT sum(e.quantity)::int FROM public.prize_chest_entries e
                WHERE e.mail_letter_id = l.id AND e.kind = 'silver' AND e.claimed_at IS NULL
                  AND e.character_id = l.recipient_character_id), 0)
            FROM public.mail_letters l
            JOIN public.character_base s ON s.id = l.sender_character_id
            LEFT JOIN public.character_base r ON r.id = l.recipient_character_id
            WHERE s.account_id = @a AND {WaitingSql}
            ORDER BY l.id DESC OFFSET @offset LIMIT @limit
            """))
        {
            list.Parameters.AddWithValue("a", accountId);
            list.Parameters.AddWithValue("offset", (page - 1) * Application.Mail.MailRules.PageSize);
            list.Parameters.AddWithValue("limit", Application.Mail.MailRules.PageSize);
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new MailSentRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetFieldValue<DateTimeOffset>(4), reader.GetInt32(5), reader.GetInt32(6)));
            }
        }

        return new MailSentPage(waiting, page, rows);
    }

    /// <summary>
    /// Takes back one of the account's waiting (unread) sent letters: it leaves the recipient's mailbox and anything it
    /// carried goes back to the sending character's Prize Chest in a "Recalled" letter. Postage is not refunded.
    /// </summary>
    public static async Task<MailRecallStatus> RecallAsync(int accountId, long letterId, CancellationToken cancellationToken)
    {
        if (!Enabled || !AttachmentsReady || _dataSource is null) return MailRecallStatus.Failed;
        try
        {
            return await ReturnLetterAsync(letterId, accountId, cancellationToken)
                ? MailRecallStatus.Recalled
                : MailRecallStatus.NotWaiting;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.WriteLine($"[mail] recall failed account={accountId} letter={letterId}: {error.GetType().Name}: {error.Message}");
            return MailRecallStatus.Failed;
        }
    }
}
