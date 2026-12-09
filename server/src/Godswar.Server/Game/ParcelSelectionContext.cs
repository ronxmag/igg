using Godswar.Server.Application.Npc;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal enum ParcelSelectionStatus
{
    Placed,
    Refused,
    Cleared
}

internal readonly record struct ParcelSelectionResult(
    ParcelSelectionStatus Status,
    int KitBagSlot,
    CompactItemEntry Item,
    ParcelItemVerdict Verdict);

/// <summary>
/// MAIL-PARCEL: what the Parcel Clerk's boxes held when each item was dropped in. Seen in the real client (rig,
/// docs/evidence/mail-parcel): every drop into a box sends 10193 {page, cell, 1}; OK first sends a deselect
/// {page, cell, 0} for every filled box (the stock "clear burst") and then the 10069 click, whose arguments 6-9 carry
/// the four boxes as page x 100 + cell (-1 = empty). The click's box words are therefore the parcel; this context only
/// keeps each item as it was when dropped, so Send can tell that a box's item changed in the bag afterwards, and checks
/// each drop at once so the player is told straight away. Deselects change nothing here.
/// </summary>
internal sealed class ParcelSelectionContext
{
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Dictionary<int, CompactItemEntry> _dropped = [];
    private readonly Dictionary<int, Infrastructure.Mail.MailParcelProbe> _probes = [];

    public ParcelSelectionContext(int accountId, int characterId, uint npcId, DateTimeOffset expiresAt,
        Func<DateTimeOffset>? utcNow = null)
    {
        AccountId = accountId;
        CharacterId = characterId;
        NpcId = npcId;
        ExpiresAt = expiresAt;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    }

    public int AccountId { get; }
    public int CharacterId { get; }
    public uint NpcId { get; }
    public DateTimeOffset ExpiresAt { get; }

    public bool IsActiveFor(int accountId, int characterId) =>
        _utcNow() < ExpiresAt && accountId == AccountId && characterId == CharacterId;

    public ParcelSelectionResult Apply(GearEnhancerItemSelectionPacket selection, string kitBag,
        IReadOnlySet<uint>? tradeRefusedItemIds = null)
    {
        var slot = selection.KitBagSlot;
        var item = KitBagSlots.GetItem(kitBag, slot);
        if (!selection.Selected)
        {
            return new(ParcelSelectionStatus.Cleared, slot, item, ParcelItemVerdict.Ok);
        }

        _dropped[slot] = item;
        var verdict = ParcelClerk.Check(item, tradeRefusedItemIds);
        return new(verdict == ParcelItemVerdict.Ok ? ParcelSelectionStatus.Placed : ParcelSelectionStatus.Refused,
            slot, item, verdict);
    }

    /// <summary>The item as it was when dropped into a box, if it was dropped while this page was open.</summary>
    public bool TryGetDropped(int kitBagSlot, out CompactItemEntry item) => _dropped.TryGetValue(kitBagSlot, out item);

    /// <summary>Step C: the database row read when the item was dropped (instance id and fingerprint for the fence).</summary>
    public void SetProbe(int kitBagSlot, Infrastructure.Mail.MailParcelProbe? probe)
    {
        if (probe is null) _probes.Remove(kitBagSlot);
        else _probes[kitBagSlot] = probe;
    }

    public bool TryGetProbe(int kitBagSlot, out Infrastructure.Mail.MailParcelProbe probe) =>
        _probes.TryGetValue(kitBagSlot, out probe!);
}

/// <summary>MAIL-PARCEL: the parcel a Send click names, read from its four box words (arguments 6-9).</summary>
internal static class ParcelBoxes
{
    public const int FirstBoxArgument = 6;

    /// <summary>The distinct bag cells in the boxes, in box order; -1 words (empty boxes) are skipped.</summary>
    public static IReadOnlyList<int> Read(IReadOnlyList<int> args)
    {
        var slots = new List<int>(ParcelClerk.MaxItems);
        for (var box = 0; box < ParcelClerk.MaxItems && FirstBoxArgument + box < args.Count; box++)
        {
            var word = args[FirstBoxArgument + box];
            if (word is >= 0 && word / 100 < GearEnhancerItemSelectionPacket.PageCount &&
                word % 100 < GearEnhancerItemSelectionPacket.SlotsPerPage)
            {
                var slot = word / 100 * GearEnhancerItemSelectionPacket.SlotsPerPage + word % 100;
                if (!slots.Contains(slot)) slots.Add(slot);
            }
        }

        return slots;
    }
}
