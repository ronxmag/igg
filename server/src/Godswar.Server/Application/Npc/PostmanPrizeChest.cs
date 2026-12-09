using Godswar.Server.Application.Finalise2;
using Godswar.Server.Application.Rates;
using Godswar.Server.Domain.World.Content;

namespace Godswar.Server.Application.Npc;

/// <summary>
/// MAIL-P0 (mail plan 2026-12-04, phase 0; the admin np3b = o1): the Postmen in the two capitals (Athens_018 and
/// Sparta_018, both at 9,-169) open the Prize Chest award tab, the same 0x40 open the Prize Chest (Athens_123 /
/// Sparta_123) uses. It is a second door to the same chest: the draw, the lease and the rows are unchanged.
/// The Megara Coast Postman (Megara_All_005) is NOT a door: he is the responder of the "Help Postman" quests, and a
/// function open there could crowd out his quest page.
/// <para>
/// The stock client draws the quest lists (flags bits 0 and 1) beside the fixed services (4, 0x20, 0x40, ...) when
/// bit 0x200 is clear (GodsWar.exe 0x5ace90, W62 notes), so a Postman with a quest for the player (Athens_018 gives
/// quest 1150) answers 0x40 | 3: the quest list and the Prize Chest in one open, as the warehouse keeper does.
/// </para>
/// <para>
/// The Sparta Postman is NOT on the map today: Sparta is published from the reference capture, which never placed
/// him, so CapturedNpcPlacementPolicy drops his published row ("dropped not-in-capture map=0 key=Sparta_018").
/// While the switch is on he is added back to the Sparta roster at map entry (same pattern as
/// EventsNpcSpawnPolicy), with his own published object id 33943, the NPC.INI template Sparta_018_Male21 and
/// position 9,-169. Back on the map, he is again the giver of his published quest 150 ("Express Delivery", Lv50-80,
/// the Sparta twin of Athens quest 1150): the quest marks, the 0x40 | 3 open and the accept all resolve him like any
/// giver. A mask on the open alone would leave the mark and the accept path live (fresh-eyes review), so the quest
/// comes back with him, the same as in Athens.
/// </para>
/// Switch mail.postman_prize_chest, seeded 0 (off): the Postmen answer as before and Sparta has no Postman.
/// </summary>
internal static class PostmanPrizeChest
{
    public const string Key = "mail.postman_prize_chest";
    public const string Category = "Mail and Postmen";

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(Key, Category, "Postmen in Athens and Sparta open the Prize Chest", "0/1",
            ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 10,
            "Game/GameClientHandler.PostmanPrizeChest.cs, Game/GameClientHandler.NpcDialogOpen.cs",
            "Lets the Postmen in Athens and Sparta open the Prize Chest. On: talking to either Postman opens the " +
            "award tab of the Storage window, beside his quest list when he has one for you, and the missing " +
            "Sparta Postman is back with his quest. Off: the Postmen answer as they did and Sparta has none. The " +
            "Megara Coast Postman does not change. Takes effect at once; in Sparta at the next login or map " +
            "change."),
    ];

    /// <summary>On only when this switch AND the Prize Chest itself are on; otherwise the Postman stays as he was.</summary>
    public static bool On =>
        ServerRates.Current.Absolute(Key) == 1 && Finalise2Rates.On(Finalise2RateKeys.PrizeChest);

    public const uint SpartaPostmanObjectId = 33_943;
    private const uint SpartaAppearance = 0x11; // captured Sparta actors (EventsNpcSpawnPolicy)

    /// <summary>
    /// The Sparta Postman to add to map 0 at entry while the switch is on; nothing when off, on another map, or when
    /// his key or id is already on the map (so a later published or GM-placed Postman is never doubled).
    /// </summary>
    public static IReadOnlyList<NpcSpawnDefinition> SpartaPostmanSpawn(short mapId,
        IReadOnlyList<NpcSpawnDefinition> existing)
    {
        if (mapId != 0 || !On || existing.Any(static npc =>
                npc.NpcKey == "Sparta_018" || npc.ObjectId == SpartaPostmanObjectId ||
                npc.InteractionId == SpartaPostmanObjectId))
        {
            return [];
        }

        return [new NpcSpawnDefinition(0, "Sparta", "Sparta_018", "Sparta_018_Male21", SpartaPostmanObjectId,
            9f, -169f, SpartaPostmanObjectId, SpartaAppearance, 1.7f, [], [])];
    }

    /// <summary>The two capital Postmen, by NPC key (their interaction ids are re-placed by the capture policy).</summary>
    public static bool IsCapitalPostman(string npcKey) =>
        string.Equals(npcKey, "Athens_018", StringComparison.Ordinal) ||
        string.Equals(npcKey, "Sparta_018", StringComparison.Ordinal);
}
