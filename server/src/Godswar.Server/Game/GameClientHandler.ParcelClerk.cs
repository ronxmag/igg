using Godswar.Server.Application.Mail;
using Godswar.Server.Application.Npc;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Infrastructure.Mail;
using Godswar.Server.Networking;
using Godswar.Server.Protocol;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

/// <summary>MAIL-PARCEL step A: the Parcel Clerk's window (<see cref="ParcelClerk"/>).</summary>
internal sealed partial class GameClientHandler
{
    private static readonly TimeSpan ParcelSelectionLifetime = TimeSpan.FromMinutes(10);

    private ParcelSelectionContext? _parcelSelectionContext;

    /// <summary>
    /// Ends the clerk's page: any NPC open, NPC menu, map or scene change. Bag changes do not end it (Send then answers
    /// 204 for a box whose item changed), so later drops still get their refusal line.
    /// </summary>
    private void ClearParcelSelection() => _parcelSelectionContext = null;

    /// <summary>
    /// One request from the clerk's function 125. The page request (no click) opens the four boxes and starts a fresh
    /// selection; the page's OK (subId 0) is Send; any other click is logged and ignored. Every word of every request is logged (the Send frame's layout is
    /// read from these lines). False when the switch is off or the NPC is not a clerk.
    /// </summary>
    private async Task<bool> TryHandleParcelClerkAsync(NpcSpawnDefinition npc, int subId, GamePacket packet,
        CancellationToken cancellationToken)
    {
        if (_account is null || _character is null || !ParcelClerk.On || !ParcelClerk.IsClerk(npc.NpcKey) ||
            !ParcelClerk.ClientSees(_clientBuild))
        {
            return false;
        }

        var args = MountFeederArguments(packet);
        Console.WriteLine($"[parcel] request character={_character.Name} npc={npc.NpcKey} sub={subId} " +
            $"args=[{string.Join(',', args)}]{EventsNpcWords(packet)}");
        if (subId < 0 && args[0] < 0)
        {
            ClearGearEnhancerSelection();
            _parcelSelectionContext = new ParcelSelectionContext(_account.Id, _character.Id, npc.InteractionId,
                DateTimeOffset.UtcNow + ParcelSelectionLifetime);
            await SendEventsNpcReplyAsync(npc, ParcelClerk.Function, [ParcelClerk.PageSubId], "ParcelPage",
                cancellationToken);
            return true;
        }

        if (subId != ParcelClerk.SendSubId)
        {
            Console.WriteLine($"[parcel] ignored click character={_character.Name} sub={subId}");
            return true;
        }

        var context = _parcelSelectionContext;
        var reply = ResolveParcelSend(npc, args, out var slots);
        _parcelSelectionContext = null;
        if (reply == ParcelClerk.ReplyWriteLetterFirst && _mailDraft is { } draft && context is not null)
        {
            reply = await PostParcelAsync(draft, context, slots, cancellationToken);
        }

        await SendEventsNpcReplyAsync(npc, ParcelClerk.Function, [reply], "ParcelSend", cancellationToken);
        return true;
    }

    /// <summary>
    /// Step C: the draft letter (Mail window "Parcel") goes with the boxes' items. The items are the database rows
    /// read when they were dropped (instance id and fingerprint); <see cref="MailStore.SendAsync(MailSendRequest, CancellationToken)"/>
    /// re-reads each FOR UPDATE and refuses any that moved or changed (204). The bag is re-read from the database after
    /// every attempt, sent or not.
    /// </summary>
    private async Task<int> PostParcelAsync(MailDraft draft, ParcelSelectionContext context, IReadOnlyList<int> slots,
        CancellationToken cancellationToken)
    {
        if (_account is null || _character is null) return ParcelClerk.ReplyParcelRefused;
        if (draft.ExpiresAt < DateTimeOffset.UtcNow)
        {
            _mailDraft = null;
            return ParcelClerk.ReplyWriteLetterFirst;
        }

        var items = new List<MailParcelItem>(slots.Count);
        foreach (var slot in slots)
        {
            if (!context.TryGetProbe(slot, out var probe)) return ParcelClerk.ReplyItemChanged;
            if (probe.TimeLimited || probe.Bound || probe.PackedPet) return ParcelClerk.ReplyRefusedItem;
            items.Add(new MailParcelItem(probe.InstanceId, slot, probe.ItemId, probe.Stack, probe.Fingerprint));
        }

        MailSendResult result;
        try
        {
            result = await SendDraftAsync(draft, items, cancellationToken);
        }
        finally
        {
            await ReloadAfterPlayerTradeAsync("mail-parcel", cancellationToken);
        }

        Console.WriteLine($"[parcel] post character={_character.Name} to={draft.Name} items={items.Count} " +
            $"silver={draft.Silver} status={result.Status} letter={result.LetterId} {result.Detail}");
        switch (result.Status)
        {
            case MailSendStatus.Sent:
            case MailSendStatus.Duplicate:
                _mailDraft = null;
                await SendEventsNpcNoticeAsync($"Parcel Clerk: your letter and {items.Count} item(s) are on their way to " +
                    $"{result.RecipientName}. They collect them at the Prize Chest.", "ParcelSent", cancellationToken);
                if (result.Status == MailSendStatus.Sent)
                {
                    await NotifyMailRecipientAsync(result.RecipientName, _character.Name, cancellationToken);
                }

                return ParcelClerk.ReplyParcelSent;
            case MailSendStatus.ItemChanged:
                return ParcelClerk.ReplyItemChanged;
            case MailSendStatus.ItemRefused:
                return ParcelClerk.ReplyRefusedItem;
            case MailSendStatus.NotEnoughSilver:
                return ParcelClerk.ReplyNoSilver;
            case MailSendStatus.DailyLimit:
                return ParcelClerk.ReplyDailyLimit;
            case MailSendStatus.NoRecipient:
            case MailSendStatus.Self:
            case MailSendStatus.Blocked:
            case MailSendStatus.MailboxFull:
                return ParcelClerk.ReplyCannotReceive;
            default:
                await SendEventsNpcNoticeAsync("Parcel Clerk: " + MailRefusalText(result, draft.Name), "ParcelRefused",
                    cancellationToken);
                return ParcelClerk.ReplyParcelRefused;
        }
    }

    /// <summary>
    /// The Send click. The parcel is the click's own four box words (arguments 6-9, page x 100 + cell): the stock
    /// client sends a deselect for every box just before it, so the 10193 drops are only snapshots. Each box is
    /// checked on the bag as it is now; an item that changed since it was dropped in is answered 204. Step A has no
    /// letters yet, so a good parcel is answered with "write your letter first" and nothing moves.
    /// </summary>
    private int ResolveParcelSend(NpcSpawnDefinition npc, int[] args, out IReadOnlyList<int> slots)
    {
        var context = _parcelSelectionContext;
        var active = context is not null && context.NpcId == npc.InteractionId &&
            context.IsActiveFor(_account!.Id, _character!.Id);
        slots = ParcelBoxes.Read(args);
        var items = slots.Select(slot => State.KitBagSlots.GetItem(_character!.KitBag, slot)).ToArray();
        var verdicts = items.Select(item => ParcelClerk.Check(item, PlayerTradeRefusedItemIds)).ToArray();
        var boxes = slots;
        for (var i = 0; i < verdicts.Length; i++)
        {
            if (verdicts[i] == ParcelItemVerdict.Ok && active && context!.TryGetProbe(boxes[i], out var probe) &&
                probe.TimeLimited)
            {
                verdicts[i] = ParcelItemVerdict.TimeLimited;
            }
        }

        // A box must hold what was dropped into it on this page: no drop on record (an old or crafted click) or a
        // different item now in that cell answers 204.
        var changed = slots.Select((slot, i) => !active || !context!.TryGetDropped(slot, out var dropped) ||
            !dropped.Equals(items[i])).ToArray();
        Console.WriteLine($"[parcel] send character={_character!.Name} items=[" +
            string.Join(',', slots.Select((slot, i) =>
                $"{slot}:{items[i].Id}x{items[i].Stack}:{verdicts[i]}{(changed[i] ? ":changed" : string.Empty)}")) + "]");
        if (!MailRules.AttachmentsOn)
        {
            return ParcelClerk.ReplyMailClosed; // nothing can be posted (letters or attachments off)
        }

        if (slots.Count == 0)
        {
            return ParcelClerk.ReplyNothingPlaced;
        }

        if (verdicts.Any(static verdict => verdict != ParcelItemVerdict.Ok))
        {
            return ParcelClerk.ReplyRefusedItem;
        }

        if (changed.Any(static c => c))
        {
            return ParcelClerk.ReplyItemChanged;
        }

        // A good parcel: with a draft letter the caller posts it (step C), without one the Mail window opens on Write.
        return ParcelClerk.ReplyWriteLetterFirst;
    }

    /// <summary>A 10193 placement while the clerk's page is open. False when no parcel page is open.</summary>
    private async Task<bool> TryApplyParcelSelectionAsync(GearEnhancerItemSelectionPacket selection,
        CancellationToken cancellationToken)
    {
        var context = _parcelSelectionContext;
        // Another NPC page's selection (Holy Stone, enhancer, class suit) is only ever created after this page was
        // cleared, so a live one wins.
        if (context is null || _account is null || _character is null || !ParcelClerk.On ||
            !ParcelClerk.ClientSees(_clientBuild) ||
            _gearEnhancerSelectionContext is not null || _holyStoneCombinationSelectionContext is not null ||
            !context.IsActiveFor(_account.Id, _character.Id))
        {
            return false;
        }

        var result = context.Apply(selection, _character.KitBag, PlayerTradeRefusedItemIds);
        if (result.Status == ParcelSelectionStatus.Placed && MailStore.Enabled)
        {
            // Step C: the database row behind the cell (instance id, fingerprint for the send fence, time limit).
            var probe = await MailStore.ProbeParcelItemAsync(_character.Id, result.KitBagSlot, cancellationToken);
            context.SetProbe(result.KitBagSlot, probe is not null && probe.ItemId == result.Item.Id &&
                probe.Stack == result.Item.Stack ? probe : null);
            if (probe is { TimeLimited: true })
            {
                result = result with { Status = ParcelSelectionStatus.Refused, Verdict = ParcelItemVerdict.TimeLimited };
            }
        }

        Console.WriteLine($"[parcel] item selection character={_character.Name} selected={selection.Selected} " +
            $"bagSlot={result.KitBagSlot} item={result.Item.Id} stack={result.Item.Stack} bound={result.Item.Bound} " +
            $"status={result.Status} verdict={result.Verdict}");
        if (result.Status == ParcelSelectionStatus.Refused)
        {
            // One line in the top box (or chat), not the modal ServerNote: a pop-up would block the next drag.
            await SendEventsNpcNoticeAsync(ParcelClerk.RefusalText(result.Verdict), "ParcelRefusal", cancellationToken);
        }

        return true;
    }
}
