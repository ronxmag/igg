using Godswar.Server.Application.Rates;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.State;

namespace Godswar.Server.Application.Npc;

/// <summary>
/// MAIL-PARCEL step A (mail plan 2026-12-04 phase 3b, ATTACH-TEST.md "Recommended design"; the admin np3c = o1): a
/// "Parcel Clerk" stands beside each capital Postman (Athens_018 / Sparta_018 at 9,-169). His window is the stock NPC
/// function window with one function, 125 ("Send a parcel", client SYS_NPC_125 and NpcFunParcel.lua): a page with the
/// four item boxes of the Holy Stone combination page. The player drags up to four items from the bag into the boxes;
/// the stock client reports each placement with 10193 {bag page, cell, selected}, and the server checks each item as it
/// is placed (<see cref="Check"/>). "Send" posts the placed items with the player's letter (step C); until letters
/// exist (step B) the clerk says to write the letter first and nothing moves.
/// <para>
/// Separate NPC (option 1 of ATTACH-TEST.md): with flags 0x200 the stock talk window draws only function rows, so a
/// parcel row on the Postman would hide his Prize Chest claim and his quest. The clerk is client data only
/// (NPC.INI <c>Athens_145_Male21</c> / <c>Sparta_145_Male21</c>, NpcName, NPCDescription, SYS_NPC_125, NpcFunParcel.lua),
/// added to the capital rosters at map entry while the switch is on, the way the Sparta Postman is.
/// </para>
/// Switch mail.parcel_clerk, seeded 0 (off): no clerk in either capital. Keep it 0 until the client with the clerk's
/// entries is published: an older client gets an NPC whose template it does not have.
/// </summary>
internal static class ParcelClerk
{
    public const string Key = "mail.parcel_clerk";

    /// <summary>The client function number (NPC_FLAG_SYS_PARCEL in NpcFunParcel.lua, label SYS_NPC_125).</summary>
    public const int Function = 125;

    /// <summary>Page 1 of the function: the four item boxes and the Send button.</summary>
    public const int PageSubId = 100;

    /// <summary>The page's OK button (seen in the real client: subId 0, the boxes in arguments 6-9).</summary>
    public const int SendSubId = 0;

    /// <summary>The four boxes of the Holy Stone combination page (FirstWin_ItemBtn1-4).</summary>
    public const int MaxItems = 4;

    /// <summary>the admin's rule: no stack above 99.</summary>
    public const int MaxStack = 99;

    /// <summary>Sealed pet (a pet packed into an item); never mailable (the admin, np3b).</summary>
    public const uint SealedPetItemId = 10_109;

    /// <summary>B-GOLD Bag (client item 4165); B-Gold is never mailable (the admin, np3b), so neither is the bag.</summary>
    public const uint BGoldBagItemId = 4_165;

    // Page 2 replies, drawn by NpcFunParcel.lua (each ends the window).
    public const int ReplyWriteLetterFirst = 201; // no draft letter yet
    public const int ReplyNothingPlaced = 202;    // Send with no box filled
    public const int ReplyRefusedItem = 203;      // a placed item may not be posted
    public const int ReplyItemChanged = 204;      // a placed item moved or changed in the bag since it was placed
    // Step C (texts already in the 1.5.18 NpcFunParcel.lua): the draft letter was refused, or went with the items.
    public const int ReplyLevel = 205;            // below level 30
    public const int ReplyNoSilver = 206;         // not enough silver for postage (+ the silver sent and its fee)
    public const int ReplyDailyLimit = 207;       // 20 letters today
    public const int ReplyCannotReceive = 208;    // unknown name, the sender, a full mailbox or blocked
    public const int ReplyParcelRefused = 210;    // anything else (the client's default text; reason in the top box)
    public const int ReplyParcelSent = 211;       // sent; waits in the recipient's Prize Chest, back after 30 days
    public const int ReplyMailClosed = 209;       // mail.letters or mail.attachments is off: nothing can be posted

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(Key, PostmanPrizeChest.Category, "Parcel Clerk beside the Postmen in Athens and Sparta", "0/1",
            ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 11,
            "Game/GameClientHandler.ParcelClerk.cs, Application/Npc/ParcelClerk.cs",
            "Puts a Parcel Clerk beside the Postman in Athens and in Sparta. Players put up to four items from the " +
            "bag in his window to post them with a letter. Bound items, B-Gold and sealed pets are refused. Until " +
            "every player has the client update with the clerk, set the clerk's lowest client build (the next " +
            "switch) so older clients do not get him. Takes effect at the next login or map change."),
    ];

    public static bool On => ServerRates.Current.Absolute(Key) == 1;

    /// <summary>
    /// Client-build gate (hot rate): with a value above 0 only sessions whose login build (twice patch.vn) is at least
    /// the value are shown the clerk; older clients never get his actor, so they never need his NPC.INI template
    /// (a 1.5.17 client crashes on a clerk it has no model for). 0 (seeded) = no gate, every session sees him.
    /// </summary>
    public const string MinimumBuildKey = "mail.parcel_clerk_min_build";

    /// <summary>Client 1.5.18, the first with the clerk's files: release 29 = 2 x (2054000 + 29).</summary>
    public const uint ExpectedClientBuild = 4_108_058;

    public static IReadOnlyList<ServerRateDefinition> GateDefinitions { get; } =
    [
        new(MinimumBuildKey, PostmanPrizeChest.Category, "Parcel Clerk: lowest client build that sees him", "build",
            ServerRateKind.Absolute, 0m, 0m, 4_294_967_295m, 1m, 14,
            "Game/GameClientHandler.NpcCatalog.cs, Application/Npc/ParcelClerk.cs",
            "0 = no gate: every player sees the Parcel Clerk. Otherwise only clients whose build (twice patch.vn) is " +
            "at least this value see him, so he can be on before the update is required. Client 1.5.18 is 4108058. " +
            "Raising it takes effect at the next login or map change. Lowering it can show him at once to older " +
            "clients already online, which crash on him: lower it only when every player has the update."),
    ];

    /// <summary>Whether a session with this login build is shown the clerk (one rates snapshot read).</summary>
    public static bool ClientSees(uint? clientBuild)
    {
        var minimum = ServerRates.Current.Absolute(MinimumBuildKey);
        return minimum <= 0 || (clientBuild is { } build && build >= minimum);
    }

    public const uint AthensObjectId = 7_981; // code actors use 7801-7999 (Pan, Hera, Romance, Hercules 7951, Titan 7961)
    public const uint SpartaObjectId = 7_982;
    public const string AthensNpcKey = "Athens_145";
    public const string SpartaNpcKey = "Sparta_145";
    public const string AthensTemplate = "Athens_145_Male21";
    public const string SpartaTemplate = "Sparta_145_Male21";
    private const uint Appearance = 0x11; // the capital Postmen's appearance type (published rows, 17)
    private const float X = 13f;          // 4 units east of the Postman (9,-169)
    private const float Z = -169f;
    private const float Facing = 1.7f;    // the Postman's facing

    public static bool IsClerk(string npcKey) =>
        string.Equals(npcKey, AthensNpcKey, StringComparison.Ordinal) ||
        string.Equals(npcKey, SpartaNpcKey, StringComparison.Ordinal);

    /// <summary>
    /// The clerk to add at map entry while the switch is on: Athens is map 1, Sparta map 0. Nothing when off, on
    /// another map, or when his key or id is already on the map (a later published or GM-placed clerk is not doubled).
    /// </summary>
    public static IReadOnlyList<NpcSpawnDefinition> Spawn(short mapId, IReadOnlyList<NpcSpawnDefinition> existing) =>
        Spawn(mapId, existing, On);

    internal static IReadOnlyList<NpcSpawnDefinition> Spawn(short mapId, IReadOnlyList<NpcSpawnDefinition> existing,
        bool on)
    {
        var (scene, key, template, id) = mapId switch
        {
            1 => ("Athens", AthensNpcKey, AthensTemplate, AthensObjectId),
            0 => ("Sparta", SpartaNpcKey, SpartaTemplate, SpartaObjectId),
            _ => (string.Empty, string.Empty, string.Empty, 0u),
        };
        if (!on || id == 0 || existing.Any(npc => npc.NpcKey == key || npc.ObjectId == id || npc.InteractionId == id))
        {
            return [];
        }

        // The scene key follows the published roster (the Postman's row first; the hydrator refuses an empty key).
        var postmanKey = mapId == 1 ? "Athens_018" : "Sparta_018";
        var model = existing.FirstOrDefault(npc => npc.NpcKey == postmanKey && !string.IsNullOrWhiteSpace(npc.SceneKey))
            ?? existing.FirstOrDefault(npc => !string.IsNullOrWhiteSpace(npc.SceneKey));
        var sceneKey = model?.SceneKey ?? scene;
        return [new NpcSpawnDefinition(mapId, sceneKey, key, template, id, X, Z, id, Appearance, Facing, [], [])];
    }

    /// <summary>Why a placed item may not be posted, or <see cref="ParcelItemVerdict.Ok"/>.</summary>
    public static ParcelItemVerdict Check(CompactItemEntry item, IReadOnlySet<uint>? tradeRefusedItemIds = null)
    {
        if (item.IsEmpty) return ParcelItemVerdict.Empty;
        if (item.Bound != 0) return ParcelItemVerdict.Bound;
        if (item.Id == SealedPetItemId) return ParcelItemVerdict.SealedPet;
        if (item.Id == BGoldBagItemId) return ParcelItemVerdict.BGold;
        if (tradeRefusedItemIds is not null && tradeRefusedItemIds.Contains(item.Id)) return ParcelItemVerdict.NotTradable;
        if (item.Stack is < 1 or > MaxStack) return ParcelItemVerdict.Stack;
        return ParcelItemVerdict.Ok;
    }

    /// <summary>The one chat line a refused placement gets (no pop-up).</summary>
    public static string RefusalText(ParcelItemVerdict verdict) => verdict switch
    {
        ParcelItemVerdict.Bound => "Parcel Clerk: bound items cannot be posted.",
        ParcelItemVerdict.SealedPet => "Parcel Clerk: sealed pets cannot be posted.",
        ParcelItemVerdict.BGold => "Parcel Clerk: B-Gold cannot be posted.",
        ParcelItemVerdict.NotTradable => "Parcel Clerk: this item cannot be posted.",
        ParcelItemVerdict.Stack => "Parcel Clerk: only stacks of 1 to 99 can be posted.",
        ParcelItemVerdict.Full => "Parcel Clerk: a parcel holds at most 4 items.",
        ParcelItemVerdict.Empty => "Parcel Clerk: that bag cell is empty.",
        ParcelItemVerdict.TimeLimited => "Parcel Clerk: items with a time limit cannot be posted.",
        _ => string.Empty,
    };
}

internal enum ParcelItemVerdict
{
    Ok,
    Empty,
    Bound,
    SealedPet,
    BGold,
    NotTradable,
    Stack,
    Full,
    TimeLimited,
}
