using Godswar.Server.Application.Mail;
using Godswar.Server.Infrastructure.EventsNpc;
using Godswar.Server.Infrastructure.Trade;
using Npgsql;

namespace Godswar.Server.Infrastructure.Mail;

/// <summary>One letter's attachments as its recipient sees them: what is still waiting at the Prize Chest.</summary>
internal sealed record MailAttachments(int Items, int Silver, int WaitingItems, int WaitingSilver);

/// <summary>One row the Parcel Clerk read when an item was placed (before any send).</summary>
internal sealed record MailParcelProbe(long InstanceId, int ItemId, short Stack, bool Bound, bool TimeLimited,
    bool PackedPet, string Fingerprint);

/// <summary>What one sweep did.</summary>
internal sealed record MailSweepResult(int Returned, int Orphans, int Closed = 0);

/// <summary>
/// MAIL-PARCEL step C (migration 264): silver and item attachments.
/// <list type="bullet">
/// <item>Posted items stay in <c>character_items</c> at location 5, owned by the SENDER, until collected. The recipient's
/// Prize Chest holds a <c>mail_item</c> row pointing at the instance (<c>item_instance_id</c>), and mail silver a
/// <c>silver</c> row; both carry <c>mail_letter_id</c>.</item>
/// <item>Collecting (the Prize Chest draw, <see cref="CollectMailItemAsync"/>) moves the row into a free open bag cell
/// of the recipient and writes the sender's 'delete' and the recipient's 'add' inventory ledger rows; mail silver is
/// paid with a currency ledger row and refused (left waiting) if it would overflow the wallet.</item>
/// <item><see cref="SweepAsync"/> (every few minutes) returns everything waiting for a recipient who is no longer
/// active to the sender as a "returned" letter (MAIL-RULES 7 Dec: letters no longer expire, and the sender may recall an
/// unread letter instead, <see cref="RecallAsync"/>): the chest rows are re-pointed, no
/// item row moves. A posted row with no waiting chest row (the recipient's character was purged, or a GM removed the
/// row) gets one back for its owner.</item>
/// </list>
/// </summary>
internal static partial class MailStore
{
    internal const string MailItemKind = "mail_item";
    internal const short PostLocation = 5;
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(10);

    /// <summary>True when migration 264's columns are present (read at start).</summary>
    public static bool AttachmentsReady { get; private set; }

    private static async Task ReadAttachmentsReadyAsync(CancellationToken cancellationToken)
    {
        if (_dataSource is null) return;
        await using var check = _dataSource.CreateCommand("""
            SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public'
                           AND table_name = 'prize_chest_entries' AND column_name = 'item_instance_id')
            """);
        AttachmentsReady = (bool)(await check.ExecuteScalarAsync(cancellationToken) ?? false);
    }

    /// <summary>The bag row in one cell, as the database holds it (the Parcel Clerk reads it when an item is placed).</summary>
    public static async Task<MailParcelProbe?> ProbeParcelItemAsync(int characterId, int kitBagSlot,
        CancellationToken cancellationToken)
    {
        if (!Enabled || _dataSource is null || kitBagSlot is < 0 or >= PlayerTradeStore.KitBagSlots) return null;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var probe = Command(connection, null, $"""
            SELECT item.id, item.prop_id, item.stack, item.bound <> 0, item.expires_at IS NOT NULL,
                   EXISTS (SELECT 1 FROM public.sealed_pet_items link WHERE link.item_instance_id = item.id),
                   {PlayerTradeStore.FingerprintSql}
            FROM public.character_items item
            WHERE item.user_id = @c AND item.item_location = 1 AND item.slot_index = @s
            """);
        probe.Parameters.AddWithValue("c", characterId);
        probe.Parameters.AddWithValue("s", (short)kitBagSlot);
        await using var reader = await probe.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new MailParcelProbe(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt16(2), reader.GetBoolean(3),
                reader.GetBoolean(4), reader.GetBoolean(5), reader.GetString(6))
            : null;
    }

    /// <summary>The attachments of one of this character's letters (null when it has none).</summary>
    public static async Task<MailAttachments?> AttachmentsAsync(int characterId, long letterId,
        CancellationToken cancellationToken)
    {
        if (!Enabled || !AttachmentsReady || _dataSource is null) return null;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var read = Command(connection, null, """
            SELECT
              count(*) FILTER (WHERE e.kind = 'mail_item')::int,
              coalesce(sum(e.quantity) FILTER (WHERE e.kind = 'silver'), 0)::int,
              count(*) FILTER (WHERE e.kind = 'mail_item' AND e.claimed_at IS NULL AND e.character_id = @c)::int,
              coalesce(sum(e.quantity) FILTER (WHERE e.kind = 'silver' AND e.claimed_at IS NULL AND e.character_id = @c), 0)::int
            FROM public.prize_chest_entries e
            JOIN public.mail_letters l ON l.id = e.mail_letter_id AND l.recipient_character_id = @c
            WHERE e.mail_letter_id = @l
            """);
        read.Parameters.AddWithValue("c", characterId);
        read.Parameters.AddWithValue("l", letterId);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var attachments = new MailAttachments(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
        return attachments.Items == 0 && attachments.Silver == 0 ? null : attachments;
    }

    private static async Task<PlayerTradeStore.LockedWallet?> LockWalletAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, int characterId, int? accountId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT account_id, "Money", "Stone", wallet_revision, inventory_revision FROM public.character_base
            WHERE id = @c AND (@a::integer IS NULL OR (account_id = @a AND lifecycle_state = 'active'))
            FOR UPDATE
            """);
        command.Parameters.AddWithValue("c", characterId);
        command.Parameters.Add(new NpgsqlParameter("a", NpgsqlTypes.NpgsqlDbType.Integer)
        {
            Value = accountId is { } id ? id : DBNull.Value
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new PlayerTradeStore.LockedWallet(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2),
            reader.GetInt64(3), reader.GetInt64(4));
    }

    /// <summary>
    /// The send fence for one posted row: re-read FOR UPDATE, it must still be the sender's, in the same bag cell, the
    /// same item and stack, with the same fingerprint (no in-place change), and postable (not bound, not time-limited,
    /// not a packed pet, stack 1-99).
    /// </summary>
    private static async Task<MailSendStatus> VerifyParcelItemAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, int senderId, MailParcelItem item, Dictionary<long, string> before,
        Dictionary<long, (int ItemId, short Stack, short Quality, short Grade)> details, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"""
            SELECT item.user_id, item.item_location, item.slot_index, item.prop_id, item.stack, item.bound,
                   item.expires_at IS NOT NULL,
                   EXISTS (SELECT 1 FROM public.sealed_pet_items link WHERE link.item_instance_id = item.id),
                   {PlayerTradeStore.FingerprintSql}, to_jsonb(item)::text, item.item_quality, item.item_grade
            FROM public.character_items item WHERE item.id = @id FOR UPDATE
            """);
        command.Parameters.AddWithValue("id", item.InstanceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return MailSendStatus.ItemChanged;
        if (reader.GetInt32(0) != senderId || reader.GetInt16(1) != PlayerTradeStore.KitBagLocation ||
            reader.GetInt16(2) != item.KitBagSlot || reader.GetInt32(3) != item.ItemId || reader.GetInt16(4) != item.Stack ||
            !string.Equals(reader.GetString(8), item.Fingerprint, StringComparison.Ordinal))
        {
            return MailSendStatus.ItemChanged;
        }

        if (reader.GetInt16(5) != 0 || reader.GetBoolean(6) || reader.GetBoolean(7) ||
            reader.GetInt16(4) is < 1 or > Application.Npc.ParcelClerk.MaxStack)
        {
            return MailSendStatus.ItemRefused;
        }

        before[item.InstanceId] = reader.GetString(9);
        details[item.InstanceId] = (reader.GetInt32(3), reader.GetInt16(4), reader.GetInt16(10), reader.GetInt16(11));
        return MailSendStatus.Sent;
    }

    private static async Task<Dictionary<long, string>> ReadItemStatesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, IEnumerable<long> ids, CancellationToken cancellationToken)
    {
        var states = new Dictionary<long, string>();
        var array = ids.Distinct().ToArray();
        if (array.Length == 0) return states;
        await using var command = Command(connection, transaction,
            "SELECT item.id, to_jsonb(item)::text FROM public.character_items item WHERE item.id = ANY(@ids)");
        command.Parameters.AddWithValue("ids", array);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) states[reader.GetInt64(0)] = reader.GetString(1);
        if (states.Count != array.Length) throw new InvalidOperationException("A posted item row could not be read back.");
        return states;
    }

    private static async Task InsertChestEntryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        int characterId, string kind, int? itemId, int quantity, short quality, short grade, string source,
        long? letterId, long? instanceId, CancellationToken cancellationToken)
    {
        await using var insert = Command(connection, transaction, """
            INSERT INTO public.prize_chest_entries (character_id, kind, item_id, quantity, item_quality, item_grade, bound,
                source, mail_letter_id, item_instance_id)
            VALUES (@c, @kind, @item, @n, @q, @g, 0, @src, @letter, @instance)
            """);
        insert.Parameters.AddWithValue("c", characterId);
        insert.Parameters.AddWithValue("kind", kind);
        insert.Parameters.Add(new NpgsqlParameter("item", NpgsqlTypes.NpgsqlDbType.Integer) { Value = itemId is { } i ? i : DBNull.Value });
        insert.Parameters.AddWithValue("n", quantity);
        insert.Parameters.AddWithValue("q", quality);
        insert.Parameters.AddWithValue("g", grade);
        insert.Parameters.AddWithValue("src", source);
        insert.Parameters.Add(new NpgsqlParameter("letter", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = letterId is { } l ? l : DBNull.Value });
        insert.Parameters.Add(new NpgsqlParameter("instance", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = instanceId is { } x ? x : DBNull.Value });
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    // ---- collecting (inside the Prize Chest draw's transaction; the recipient's row is locked) ----------------------

    /// <summary>
    /// Pays one waiting <c>mail_item</c> row: its posted instance moves into the lowest free open bag cell of the
    /// collector, with the owner's 'delete' and the collector's 'add' ledger rows (one 'move' row when the collector is
    /// the owner, a returned parcel). False, with nothing changed, when the bag has no free open cell or the row is
    /// not where it should be. The caller wraps this in a savepoint.
    /// </summary>
    internal static async Task<bool> CollectMailItemAsync(EventsNpcTransaction tx, long entryId, long instanceId)
    {
        var connection = tx.Connection;
        var transaction = tx.Transaction;
        var token = tx.Token;
        var collector = tx.CharacterId;

        int owner;
        string before;
        await using (var read = Command(connection, transaction, """
            SELECT user_id, to_jsonb(item)::text FROM public.character_items item
            WHERE id = @id AND item_location = 5 FOR UPDATE
            """))
        {
            read.Parameters.AddWithValue("id", instanceId);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return false;
            owner = reader.GetInt32(0);
            before = reader.GetString(1);
        }

        // Both character rows in id order (the collector's is already held by the draw), then the bag.
        var wallets = new Dictionary<int, PlayerTradeStore.LockedWallet>();
        foreach (var id in new[] { owner, collector }.Distinct().Order())
        {
            if (await LockWalletAsync(connection, transaction, id, null, token) is not { } wallet) return false;
            wallets[id] = wallet;
        }

        var occupied = new HashSet<int>();
        await using (var bag = Command(connection, transaction,
                         "SELECT slot_index FROM public.character_items WHERE user_id = @c AND item_location = 1 FOR UPDATE"))
        {
            bag.Parameters.AddWithValue("c", collector);
            await using var reader = await bag.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) occupied.Add(reader.GetInt16(0));
        }

        var open = Math.Min(PlayerTradeStore.KitBagSlots,
            await State.KitBagCapacity.ReadOpenSlotsAsync(connection, transaction, collector, token));
        var slot = Enumerable.Range(0, open).Where(cell => !occupied.Contains(cell)).DefaultIfEmpty(-1).First();
        if (slot < 0) return false;

        if (!await PlayerTradeStore.EnsureBaselineAsync(connection, transaction, wallets[collector].AccountId, collector, token) ||
            !await PlayerTradeStore.EnsureBaselineAsync(connection, transaction, wallets[owner].AccountId, owner, token))
        {
            return false;
        }

        await using (var move = Command(connection, transaction, """
            UPDATE public.character_items SET user_id = @to, item_location = 1, slot_index = @slot, updated_at = now()
            WHERE id = @id AND user_id = @from AND item_location = 5
            """))
        {
            move.Parameters.AddWithValue("to", collector);
            move.Parameters.AddWithValue("slot", (short)slot);
            move.Parameters.AddWithValue("id", instanceId);
            move.Parameters.AddWithValue("from", owner);
            if (await move.ExecuteNonQueryAsync(token) != 1) return false;
        }

        var after = (await ReadItemStatesAsync(connection, transaction, [instanceId], token))[instanceId];
        var operation = Guid.NewGuid();
        if (owner == collector)
        {
            var wallet = wallets[owner];
            await PlayerTradeStore.WriteCharacterEvidenceAsync(connection, transaction, Family, operation, wallet.AccountId,
                owner, owner, wallet, wallet.Silver, wallet.Gold, [new(instanceId, "move", before, after)], token);
        }
        else
        {
            var from = wallets[owner];
            var to = wallets[collector];
            await PlayerTradeStore.WriteCharacterEvidenceAsync(connection, transaction, Family, operation, from.AccountId,
                owner, collector, from, from.Silver, from.Gold, [new(instanceId, "delete", before, null)], token);
            await PlayerTradeStore.WriteCharacterEvidenceAsync(connection, transaction, Family, operation, to.AccountId,
                collector, owner, to, to.Silver, to.Gold, [new(instanceId, "add", null, after)], token);
        }

        Console.WriteLine($"[mail] collected entry={entryId} item={instanceId} from={owner} to={collector} slot={slot}");
        return true;
    }

    /// <summary>
    /// Pays one waiting mail silver row into the collector's wallet with a currency ledger row. False (left waiting)
    /// when it would take the wallet past its limit.
    /// </summary>
    internal static async Task<bool> CollectMailSilverAsync(EventsNpcTransaction tx, long entryId, int amount)
    {
        var connection = tx.Connection;
        var transaction = tx.Transaction;
        var token = tx.Token;
        if (await LockWalletAsync(connection, transaction, tx.CharacterId, null, token) is not { } wallet) return false;
        if ((long)wallet.Silver + amount > int.MaxValue) return false;
        if (!await PlayerTradeStore.EnsureBaselineAsync(connection, transaction, wallet.AccountId, tx.CharacterId, token))
        {
            return false;
        }

        await PlayerTradeStore.WriteCharacterEvidenceAsync(connection, transaction, Family, Guid.NewGuid(), wallet.AccountId,
            tx.CharacterId, tx.CharacterId, wallet, wallet.Silver + amount, wallet.Gold, [], token);
        Console.WriteLine($"[mail] collected entry={entryId} silver={amount} to={tx.CharacterId}");
        return true;
    }

    /// <summary>Whether this sender already sent a letter under the request key (a draft must use a fresh key).</summary>
    public static async Task<bool> RequestKeyUsedAsync(int senderId, string requestKey, CancellationToken cancellationToken)
    {
        if (!Enabled || !AttachmentsReady || _dataSource is null) return false;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var check = Command(connection, null,
            "SELECT EXISTS (SELECT 1 FROM public.mail_letters WHERE sender_character_id = @s AND request_key = @k)");
        check.Parameters.AddWithValue("s", senderId);
        check.Parameters.AddWithValue("k", requestKey);
        return await check.ExecuteScalarAsync(cancellationToken) is true;
    }

    // ---- returns ---------------------------------------------------------------------------------------------------

    /// <summary>Runs <see cref="SweepAsync"/> now and then every 10 minutes until the server stops.</summary>
    public static async Task RunSweepLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(SweepEvery);
        do
        {
            try
            {
                // Returns run whatever the switches say: a parcel must come back even while mail is switched off.
                if (Enabled && AttachmentsReady)
                {
                    var result = await SweepAsync(cancellationToken);
                    if (result.Returned > 0 || result.Orphans > 0 || result.Closed > 0)
                    {
                        Console.WriteLine(
                            $"[mail] sweep returned={result.Returned} orphans={result.Orphans} closed={result.Closed}");
                    }
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Console.WriteLine($"[mail] sweep failed: {error.GetType().Name}: {error.Message}");
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    /// <summary>
    /// Sends back what cannot reach its recipient: (1) a player letter past its expiry (none since MAIL-RULES, 7 Dec 2026), or whose recipient is no longer
    /// active, with attachments still waiting, becomes a "returned" letter to its sender, the waiting chest rows move to
    /// the sender's chest (no item row moves: the sender still owns them); (2) a posted row with no waiting chest row
    /// gets one in its owner's chest. Each letter is its own transaction.
    /// </summary>
    public static async Task<MailSweepResult> SweepAsync(CancellationToken cancellationToken)
    {
        if (!Enabled || !AttachmentsReady || _dataSource is null) return new(0, 0, 0);
        var due = new List<long>();
        await using (var connection = await _dataSource.OpenConnectionAsync(cancellationToken))
        await using (var find = Command(connection, null, """
            SELECT DISTINCT l.id FROM public.mail_letters l
            JOIN public.prize_chest_entries e ON e.mail_letter_id = l.id AND e.claimed_at IS NULL
                                             AND e.character_id = l.recipient_character_id
            JOIN public.character_base r ON r.id = l.recipient_character_id
            WHERE l.kind = 'player' AND l.returned_at IS NULL AND l.sender_character_id IS NOT NULL
              AND (l.expires_at <= now() OR r.lifecycle_state <> 'active')
            ORDER BY l.id LIMIT 500
            """))
        await using (var reader = await find.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) due.Add(reader.GetInt64(0));
        }

        var returned = 0;
        foreach (var letterId in due)
        {
            if (await ReturnLetterAsync(letterId, null, cancellationToken)) returned++;
        }

        int orphans;
        await using (var connection = await _dataSource.OpenConnectionAsync(cancellationToken))
        await using (var adopt = Command(connection, null, """
            WITH orphan AS (
                SELECT item.id, item.user_id, item.prop_id, item.stack, item.item_quality, item.item_grade
                FROM public.character_items item
                WHERE item.item_location = 5
                  AND NOT EXISTS (SELECT 1 FROM public.prize_chest_entries e
                                  WHERE e.item_instance_id = item.id AND e.claimed_at IS NULL)
                FOR UPDATE OF item SKIP LOCKED)
            INSERT INTO public.prize_chest_entries (character_id, kind, item_id, quantity, item_quality, item_grade, bound,
                source, note, item_instance_id)
            SELECT user_id, 'mail_item', prop_id, stack, item_quality, item_grade, 0, 'mail-return',
                   'A parcel that could not be delivered came back.', id
            FROM orphan
            ON CONFLICT DO NOTHING
            """))
        {
            orphans = await adopt.ExecuteNonQueryAsync(cancellationToken);
        }

        // (3) a waiting parcel row whose item is no longer in the post (moved by hand, or deleted: the key is then
        // NULL) can never be drawn; close it so the chest does not show it for ever. Nothing else changes.
        int closed;
        await using (var connection = await _dataSource.OpenConnectionAsync(cancellationToken))
        await using (var close = Command(connection, null, """
            UPDATE public.prize_chest_entries e
            SET claimed_at = now(),
                note = left(coalesce(e.note || ' ', '') || '[closed: the item was no longer in the post]', 400)
            WHERE e.kind = 'mail_item' AND e.claimed_at IS NULL
              AND NOT EXISTS (SELECT 1 FROM public.character_items item
                              WHERE item.id = e.item_instance_id AND item.item_location = 5)
            """))
        {
            closed = await close.ExecuteNonQueryAsync(cancellationToken);
        }

        return new(returned, orphans, closed);
    }

    /// <summary>
    /// Sends a letter's waiting silver and items back to its sender as a "returned" letter. The sweep calls it with
    /// <paramref name="recallAccountId"/> null (nothing waiting = nothing done). MAIL-RULES recall passes the sender's
    /// account: the letter must then still be waiting (<see cref="WaitingSql"/>, so never once read) and sent from that
    /// account; it is taken out of the recipient's mailbox (deleted_by 'recall') even when it carried nothing. Same locks
    /// in the same order as the sweep: the letter row, then its waiting chest rows.
    /// </summary>
    private static async Task<bool> ReturnLetterAsync(long letterId, int? recallAccountId,
        CancellationToken cancellationToken)
    {
        var recall = recallAccountId is not null;
        await using var connection = await _dataSource!.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        long senderId;
        int recipientId;
        string subject, recipientName;
        await using (var letter = Command(connection, transaction, recall
            ? $"""
              SELECT l.sender_character_id, l.recipient_character_id, l.subject, coalesce(r.name, '')
              FROM public.mail_letters l
              JOIN public.character_base s ON s.id = l.sender_character_id
              LEFT JOIN public.character_base r ON r.id = l.recipient_character_id
              WHERE l.id = @l AND s.account_id = @a AND {WaitingSql}
              FOR UPDATE OF l
              """
            : """
              SELECT l.sender_character_id, l.recipient_character_id, l.subject, coalesce(r.name, '')
              FROM public.mail_letters l LEFT JOIN public.character_base r ON r.id = l.recipient_character_id
              WHERE l.id = @l AND l.returned_at IS NULL AND l.sender_character_id IS NOT NULL
              FOR UPDATE OF l
              """))
        {
            letter.Parameters.AddWithValue("l", letterId);
            if (recall) letter.Parameters.AddWithValue("a", recallAccountId!.Value);
            await using var reader = await letter.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.DisposeAsync();
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            senderId = reader.GetInt32(0);
            recipientId = reader.GetInt32(1);
            subject = reader.GetString(2);
            recipientName = reader.GetString(3);
        }

        // Lock what is still waiting; a draw that got there first has already claimed it.
        var waiting = new List<long>();
        await using (var lockEntries = Command(connection, transaction, """
            SELECT id FROM public.prize_chest_entries
            WHERE mail_letter_id = @l AND character_id = @r AND claimed_at IS NULL FOR UPDATE
            """))
        {
            lockEntries.Parameters.AddWithValue("l", letterId);
            lockEntries.Parameters.AddWithValue("r", recipientId);
            await using var reader = await lockEntries.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) waiting.Add(reader.GetInt64(0));
        }

        if (waiting.Count == 0 && !recall)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        long returnedId = 0;
        if (waiting.Count > 0)
        {
        await using (var insert = Command(connection, transaction, """
            INSERT INTO public.mail_letters (recipient_character_id, sender_character_id, sender_name, kind, subject, body,
                postage, expires_at)
            VALUES (@s, NULL, 'Postman', 'returned', @subject, @body, 0, transaction_timestamp() + make_interval(years => @years))
            RETURNING id
            """))
        {
            insert.Parameters.AddWithValue("s", (int)senderId);
            insert.Parameters.AddWithValue("subject",
                MailRules.Clean((recall ? "Recalled: " : "Returned: ") + subject, MailRules.MaxSubjectLength));
            insert.Parameters.AddWithValue("body", MailRules.Clean(recall
                    ? $"You recalled your letter to {recipientName}. What it carried is waiting for you at the Prize Chest."
                    : $"Your letter to {recipientName} was not collected. What it carried is waiting for you at the Prize Chest.",
                MailRules.MaxBodyLength));
            insert.Parameters.AddWithValue("years", MailRules.KeepYears);
            returnedId = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }

        await using (var move = Command(connection, transaction, """
            UPDATE public.prize_chest_entries SET character_id = @s, mail_letter_id = @n, source = 'mail-return:' || @l::text
            WHERE id = ANY(@ids) AND claimed_at IS NULL
            """))
        {
            move.Parameters.AddWithValue("s", (int)senderId);
            move.Parameters.AddWithValue("n", returnedId);
            move.Parameters.AddWithValue("l", letterId);
            move.Parameters.AddWithValue("ids", waiting.ToArray());
            await move.ExecuteNonQueryAsync(cancellationToken);
        }
        }

        // A recalled letter also leaves the recipient's mailbox (it was never read).
        await using (var mark = Command(connection, transaction, recall
                         ? """
                           UPDATE public.mail_letters SET returned_at = now(),
                               deleted_at = coalesce(deleted_at, now()), deleted_by = coalesce(deleted_by, 'recall')
                           WHERE id = @l
                           """
                         : "UPDATE public.mail_letters SET returned_at = now() WHERE id = @l"))
        {
            mark.Parameters.AddWithValue("l", letterId);
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        Console.WriteLine($"[mail] {(recall ? "recalled" : "returned")} letter={letterId} to sender={senderId} " +
            $"as={returnedId} rows={waiting.Count}");
        return true;
    }
}
