using System.Globalization;
using Godswar.Server.Application.Finalise2;
using Godswar.Server.Application.Mail;
using Godswar.Server.Infrastructure.Mail;
using Godswar.Server.Protocol;

namespace Godswar.Server.Game;

/// <summary>
/// MAIL-PARCEL step B: the player command <c>/mail</c> (<see cref="MailCommand"/>), typed in chat or sent by the Mail
/// window over the GM-panel channel. The window (version-2 frames) gets machine lines "mail|CODE|..." that Mail.lua
/// parses; chat gets plain sentences. Consumed here, never echoed to map chat. Switch mail.letters (0 = "mail|off").
/// </summary>
internal sealed partial class GameClientHandler
{
    private static readonly TimeSpan MailSendInterval = TimeSpan.FromSeconds(3);
    private DateTimeOffset _mailNextSendAt = DateTimeOffset.MinValue;
    private static readonly TimeSpan MailDraftLifetime = TimeSpan.FromMinutes(30);
    private MailDraft? _mailDraft;

    private async Task<bool> HandlePlayerMailCommandAsync(GamePacket packet, CancellationToken cancellationToken)
    {
        if (!TryReadTalkText(packet.Payload, out var text))
        {
            return false;
        }

        var offset = DeveloperCommandText.FindBodyOffset(text);
        var command = offset < 0 ? null : MailCommand.Parse(text[offset..]);
        if (command is null)
        {
            return false;
        }

        if (_account is null || _character is null)
        {
            return true;
        }

        var window = _gmPanelReplyBuffer is not null;
        Task Reply(string machine, string human) =>
            SendDeveloperItemFeedbackAsync(packet, window ? MailCommand.Prefix + machine : "[mail] " + human,
                cancellationToken);

        if (!MailRules.On)
        {
            await Reply("off", "Mail is closed at the moment.");
            return true;
        }

        if (!MailStore.Enabled)
        {
            await Reply("wait", "Mail is not available on this server yet.");
            return true;
        }

        try
        {
            await RunPlayerMailCommandAsync(command, window, Reply, packet, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A database fault (or the tables undone under a running server) must not end the player's session.
            Console.WriteLine($"[mail] {command.Verb} failed for character={_character.Name}: {error.GetType().Name}: {error.Message}");
            await Reply("wait", "Mail is not available right now.");
        }

        return true;
    }

    private async Task RunPlayerMailCommandAsync(MailCommand command, bool window, Func<string, string, Task> Reply,
        GamePacket packet, CancellationToken cancellationToken)
    {
        if (_character is null) return;
        switch (command.Verb)
        {
            case MailVerb.List:
            {
                var page = await MailStore.ListAsync(_character.Id, command.Page, cancellationToken);
                if (page is null)
                {
                    await Reply("wait", "Mail is not available right now.");
                    break;
                }

                var pages = Math.Max(1, (page.Total + MailRules.PageSize - 1) / MailRules.PageSize);
                if (window)
                {
                    await Reply($"L|{page.Page}|{pages}|{page.Unread}|{page.Total}", string.Empty);
                    foreach (var letter in page.Letters)
                    {
                        await Reply($"l|{letter.Id}|{MailRules.Out(letter.SenderName, 32)}|" +
                            $"{MailRules.Out(letter.Subject, MailRules.MaxSubjectLength)}|{(letter.Read ? 1 : 0)}|" +
                            DaysLeft(letter), string.Empty);
                    }
                }
                else
                {
                    await Reply(string.Empty, page.Total == 0
                        ? "Your mailbox is empty."
                        : $"{page.Unread} unread of {page.Total} letters (page {page.Page} of {pages}). /mail read ID to read one.");
                    foreach (var letter in page.Letters)
                    {
                        await Reply(string.Empty, $"#{letter.Id} from {letter.SenderName}: {letter.Subject}" +
                            (letter.Read ? string.Empty : " (new)"));
                    }
                }

                break;
            }
            case MailVerb.Read:
            {
                var letter = await MailStore.ReadAsync(_character.Id, command.Id, cancellationToken);
                if (letter is null)
                {
                    await Reply($"R|err|{command.Id}", $"There is no letter #{command.Id} in your mailbox.");
                    break;
                }

                var date = letter.CreatedAt.ToString("d MMM", CultureInfo.InvariantCulture);
                await Reply($"R|{letter.Id}|{MailRules.Out(letter.SenderName, 32)}|{MailRules.Out(letter.Kind, 16)}|{date}|" +
                    $"{DaysLeft(letter)}|{MailRules.Out(letter.Subject, MailRules.MaxSubjectLength)}|" +
                    MailRules.Out(letter.Body, MailRules.MaxBodyLength),
                    $"Letter #{letter.Id} from {letter.SenderName} ({date}): {letter.Subject} - {letter.Body}");
                if (await MailStore.AttachmentsAsync(_character.Id, letter.Id, cancellationToken) is { } attached)
                {
                    // Step C: a line the window shows under the letter (an older window ignores the code).
                    await Reply($"A|{letter.Id}|{attached.Items}|{attached.Silver}|{attached.WaitingItems}|{attached.WaitingSilver}",
                        attached.WaitingItems + attached.WaitingSilver > 0
                            ? $"It carries {Attached(attached)}: collect it at the Prize Chest (the Postman opens it)."
                            : $"It carried {Attached(attached)}, already collected.");
                }

                break;
            }
            case MailVerb.Delete:
            {
                var deleted = await MailStore.DeleteAsync(_character.Id, command.Id, cancellationToken);
                await Reply(deleted ? $"D|ok|{command.Id}" : $"D|err|{command.Id}",
                    deleted ? $"Letter #{command.Id} deleted." : $"There is no letter #{command.Id} in your mailbox.");
                break;
            }
            case MailVerb.Send:
                await SendMailLetterAsync(command, Reply, cancellationToken);
                break;
            case MailVerb.Sent:
            {
                // MAIL-RULES: the account's waiting (unread) sent letters, the ones that count toward the cap.
                var sent = await MailStore.SentAsync(_account!.Id, command.Page, cancellationToken);
                if (sent is null)
                {
                    await Reply("wait", "Mail is not available right now.");
                    break;
                }

                var pages = Math.Max(1, (sent.Waiting + MailRules.PageSize - 1) / MailRules.PageSize);
                if (window)
                {
                    await Reply($"T|{sent.Page}|{pages}|{sent.Waiting}|{MailRules.OutboxCap}", string.Empty);
                    foreach (var letter in sent.Letters)
                    {
                        await Reply($"t|{letter.Id}|{MailRules.Out(letter.RecipientName, 32)}|" +
                            $"{MailRules.Out(letter.Subject, MailRules.MaxSubjectLength)}|" +
                            $"{letter.CreatedAt.ToString("d MMM", CultureInfo.InvariantCulture)}|{letter.Items}|{letter.Silver}|" +
                            MailRules.Out(letter.SenderName, 32), string.Empty);
                    }
                }
                else
                {
                    await Reply(string.Empty, sent.Waiting == 0
                        ? $"No letters waiting to be read. Your account may have {MailRules.OutboxCap} at a time."
                        : $"{sent.Waiting} of {MailRules.OutboxCap} letters waiting to be read (page {sent.Page} of {pages}). " +
                          "/mail recall ID takes one back.");
                    foreach (var letter in sent.Letters)
                    {
                        await Reply(string.Empty, $"#{letter.Id} to {letter.RecipientName}: {letter.Subject}" +
                            (letter.Items + letter.Silver > 0 ? " (carries " + Attached(new MailAttachments(letter.Items,
                                letter.Silver, letter.Items, letter.Silver)) + ")" : string.Empty));
                    }
                }

                break;
            }
            case MailVerb.Recall:
            {
                var recalled = await MailStore.RecallAsync(_account!.Id, command.Id, cancellationToken);
                Console.WriteLine($"[mail] recall character={_character.Name} letter={command.Id} status={recalled}");
                await Reply(recalled switch
                    {
                        MailRecallStatus.Recalled => $"C|ok|{command.Id}",
                        MailRecallStatus.NotWaiting => $"C|err|{command.Id}",
                        _ => "wait",
                    },
                    recalled switch
                    {
                        MailRecallStatus.Recalled =>
                            $"Letter #{command.Id} recalled. Anything it carried is back for you at the Prize Chest.",
                        MailRecallStatus.NotWaiting =>
                            $"Letter #{command.Id} cannot be recalled: it has been read, or it is not one of yours.",
                        _ => "Mail is not available right now.",
                    });
                break;
            }
            case MailVerb.Draft:
                await SaveMailDraftAsync(command, Reply);
                break;
            case MailVerb.Block:
            case MailVerb.Unblock:
            {
                var block = command.Verb == MailVerb.Block;
                var name = block && command.Id > 0
                    ? await MailStore.BlockLetterSenderAsync(_character.Id, command.Id, cancellationToken)
                    : await MailStore.SetBlockAsync(_character.Id, command.Name, block, cancellationToken);
                await Reply(name is null ? "B|err|noname" : $"B|ok|{(block ? 1 : 0)}|{name}",
                    name is null ? (command.Id > 0 ? $"Letter #{command.Id} has no player sender to block."
                        : $"There is no character called {command.Name}.")
                        : block ? $"{name} can no longer send you letters." : $"{name} can send you letters again.");
                break;
            }
            case MailVerb.Blocks:
            {
                var names = await MailStore.BlocksAsync(_character.Id, cancellationToken);
                await Reply("b|" + string.Join(',', names),
                    names.Count == 0 ? "You have blocked nobody." : "Blocked: " + string.Join(", ", names));
                break;
            }
            default:
                await SendDeveloperItemFeedbackAsync(packet, window ? MailCommand.HelpText : "[mail] " +
                    MailCommand.HelpText[(MailCommand.Prefix.Length + 5)..], cancellationToken);
                break;
        }
    }

    /// <summary>The window's form checks shared by Send and Parcel (draft); null when the letter may be written.</summary>
    private (string Code, string Text)? CheckMailForm(MailCommand command)
    {
        if (_character!.Level < MailRules.SendLevel)
        {
            return ("level", $"You must be level {MailRules.SendLevel} or higher to send letters.");
        }

        if (command.Name.Length is 0 or > MailRules.MaxNameLength || command.Subject.Length == 0 ||
            command.Body.Length == 0)
        {
            return ("form", "Write the name, a subject and some text.");
        }

        if (command.Silver != 0 && (!MailRules.AttachmentsOn || !Finalise2Rates.On(Finalise2RateKeys.PrizeChest)))
        {
            return ("attach", "Silver cannot be sent with letters at the moment.");
        }

        if (command.Silver is < 0 or > MailRules.MaxSilver)
        {
            return ("silvermax", $"At most {MailRules.MaxSilver:N0} silver can go in one letter.");
        }

        return null;
    }

    private async Task SendMailLetterAsync(MailCommand command, Func<string, string, Task> reply,
        CancellationToken cancellationToken)
    {
        if (_account is null || _character is null) return;
        if (CheckMailForm(command) is { } problem)
        {
            await reply("S|err|" + problem.Code, problem.Text);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now < _mailNextSendAt)
        {
            await reply("S|err|busy", "Please wait a moment before sending another letter.");
            return;
        }

        _mailNextSendAt = now + MailSendInterval;
        var result = await SendDraftAsync(new MailDraft(command.Name, command.Subject, command.Body, command.Silver,
            command.RequestKey, now), [], cancellationToken);
        switch (result.Status)
        {
            case MailSendStatus.Sent:
            case MailSendStatus.Duplicate:
                // A repeat of a Send already made (same request key) is answered the same way and charged nothing.
                // Field 5 is the postage charged (100 + the 1% fee on silver sent); field 8 the silver sent with the letter.
                await reply($"S|ok|{result.RecipientName}|{MailRules.Postage + MailRules.SilverFee(command.Silver)}|" +
                    $"{result.SentToday}|{MailRules.LettersPerDay}|{command.Silver}",
                    $"Letter sent to {result.RecipientName}" +
                    (command.Silver > 0 ? $" with {command.Silver:N0} silver" : string.Empty) +
                    $". {MailRules.LettersPerDay - result.SentToday} letters left today.");
                if (result.Status == MailSendStatus.Sent)
                {
                    await NotifyMailRecipientAsync(result.RecipientName, _character.Name, cancellationToken);
                }

                break;
            case MailSendStatus.Failed:
            case MailSendStatus.Unavailable:
            case MailSendStatus.CharacterMissing:
                _mailNextSendAt = DateTimeOffset.MinValue;
                await reply("S|err|failed", "The letter could not be sent. Nothing was taken.");
                break;
            default:
                await reply("S|err|" + MailRefusalCode(result.Status), MailRefusalText(result, command.Name));
                if (result.Status == MailSendStatus.OutboxFull)
                {
                    // The 1.5.18 window knows no "outbox" code (it shows "could not be sent"), so one line in the top box
                    // says why and what to do. Not a pop-up.
                    await _registry.SendServerInfoAsync(_session,
                        $"You have {MailRules.OutboxCap} letters waiting to be read. Type /mail sent, then /mail recall ID.",
                        cancellationToken);
                }

                break;
        }
    }

    /// <summary>
    /// Sends a letter (and, from the Parcel Clerk, its items) and brings this character's wallet up to date. Every
    /// Send, the window's and the clerk's, goes through here.
    /// </summary>
    private async Task<MailSendResult> SendDraftAsync(MailDraft draft, IReadOnlyList<MailParcelItem> items,
        CancellationToken cancellationToken)
    {
        var result = await MailStore.SendAsync(new MailSendRequest(_account!.Id, _character!.Id, _character.Name,
            draft.Name, draft.Subject, draft.Body, MailRules.DayStartUtc(_realmCalendar, DateTimeOffset.UtcNow),
            draft.Silver, draft.RequestKey, items), cancellationToken);
        Console.WriteLine($"[mail] send character={_character.Name} to={draft.Name} status={result.Status} " +
            $"letter={result.LetterId} silver={draft.Silver} items={items.Count} silverAfter={result.SilverAfter} " +
            $"today={result.SentToday} key={draft.RequestKey ?? "-"}");
        if (result.Status == MailSendStatus.Sent)
        {
            _character.Silver = result.SilverAfter;
            _registry.UpdateCharacter(_session, _character, advanceWorldRevision: false);
            await _session.SendAsync(BuildLocalPlayerStatusUpdate(), cancellationToken, "MailPostage");
        }

        return result;
    }

    /// <summary>
    /// Step C, the window's "Parcel": keeps the letter as this character's one draft (nothing is charged) until the
    /// Parcel Clerk posts it with the items. Kept for 30 minutes, in this session only.
    /// </summary>
    private async Task SaveMailDraftAsync(MailCommand command, Func<string, string, Task> reply)
    {
        if (CheckMailForm(command) is { } problem)
        {
            await reply("W|err|" + problem.Code, problem.Text);
            return;
        }

        if (!MailRules.AttachmentsOn || !Finalise2Rates.On(Finalise2RateKeys.PrizeChest))
        {
            await reply("W|err|attach", "Items cannot be posted at the moment.");
            return;
        }

        if (command.RequestKey is { } key && await MailStore.RequestKeyUsedAsync(_character!.Id, key, CancellationToken.None))
        {
            await reply("W|err|key", "That letter was already sent. Press Parcel again to keep it as a new letter.");
            return;
        }

        _mailDraft = new MailDraft(command.Name, command.Subject, command.Body, command.Silver, command.RequestKey,
            DateTimeOffset.UtcNow + MailDraftLifetime);
        await reply($"W|ok|{MailRules.Out(command.Name, MailRules.MaxNameLength)}",
            $"Letter to {command.Name} kept. Take the items to the Parcel Clerk beside the Postman.");
    }

    private static string MailRefusalCode(MailSendStatus status) => status switch
    {
        MailSendStatus.NoRecipient => "noname",
        MailSendStatus.Self => "self",
        MailSendStatus.Blocked or MailSendStatus.MailboxFull => "refused",
        MailSendStatus.DailyLimit => "daily",
        MailSendStatus.NotEnoughSilver => "silver",
        MailSendStatus.ItemChanged or MailSendStatus.ItemRefused => "items",
        MailSendStatus.KeyReused => "key",
        MailSendStatus.OutboxFull => "outbox",
        _ => "failed",
    };

    private static string MailRefusalText(MailSendResult result, string name) => result.Status switch
    {
        MailSendStatus.NoRecipient => $"There is no character called {name}.",
        MailSendStatus.Self => "You cannot send a letter to yourself.",
        MailSendStatus.Blocked or MailSendStatus.MailboxFull => $"{result.RecipientName} cannot receive your letter now.",
        MailSendStatus.DailyLimit => $"You have sent {MailRules.LettersPerDay} letters today. Try again tomorrow.",
        MailSendStatus.NotEnoughSilver => $"You need the postage ({MailRules.Postage} silver), the silver you send and 1% of it.",
        MailSendStatus.ItemChanged => "An item changed in your bag. Place it again.",
        MailSendStatus.ItemRefused => "One of the items cannot be posted.",
        MailSendStatus.KeyReused => "That letter was already sent. Press Send again to send it as a new letter.",
        MailSendStatus.OutboxFull =>
            $"You have {MailRules.OutboxCap} letters waiting to be read. Recall one (/mail sent, /mail recall ID) to send more.",
        _ => "The letter could not be sent. Nothing was taken.",
    };

    /// <summary>One line in the recipient's top box (or chat) if they are online. No pop-up.</summary>
    private async Task NotifyMailRecipientAsync(string recipientName, string senderName,
        CancellationToken cancellationToken)
    {
        var online = _registry.FindOnlineCharacter(recipientName);
        if (online is null) return;
        try
        {
            await _registry.SendServerInfoAsync(online.Session,
                $"New letter from {senderName}. Open Mail or type /mail.", cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.WriteLine($"[mail] notify failed recipient={recipientName}: {error.Message}");
        }
    }

    /// <summary>At world entry: one line when there are unread letters.</summary>
    private async Task SendMailLoginLineAsync(CancellationToken cancellationToken)
    {
        if (_character is null || !MailRules.On || !MailStore.Enabled) return;
        try
        {
            var unread = await MailStore.UnreadAsync(_character.Id, cancellationToken);
            if (unread > 0)
            {
                await _registry.SendServerInfoAsync(_session,
                    unread == 1 ? "You have 1 unread letter. Open Mail or type /mail."
                        : $"You have {unread} unread letters. Open Mail or type /mail.", cancellationToken);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.WriteLine($"[mail] login line failed character={_character.Name}: {error.Message}");
        }
    }

    private static string Attached(MailAttachments attached) =>
        string.Join(" and ", new[]
        {
            attached.Items > 0 ? (attached.Items == 1 ? "1 item" : $"{attached.Items} items") : null,
            attached.Silver > 0 ? $"{attached.Silver:N0} silver" : null,
        }.Where(static part => part is not null));

    // MAIL-RULES: letters never expire. The field stays for the 1.5.18 window, which prints it as "N days left".
    private static int DaysLeft(MailLetterRow letter) =>
        Math.Clamp((int)Math.Ceiling((letter.ExpiresAt - DateTimeOffset.UtcNow).TotalDays), 0, MailRules.DaysLeftShown);
}

/// <summary>MAIL-PARCEL step C: a letter kept for the Parcel Clerk (the window's Send uses it without keeping it).</summary>
internal sealed record MailDraft(string Name, string Subject, string Body, int Silver, string? RequestKey,
    DateTimeOffset ExpiresAt);
