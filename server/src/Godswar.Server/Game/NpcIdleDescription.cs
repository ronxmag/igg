using Godswar.Server.Application.Rates;
using Godswar.Server.Application.World;

namespace Godswar.Server.Game;

/// <summary>
/// NPC-OPEN (W62, family A of the 2 Dec NPC sweep, O46 part 1): a GM-placed NPC with no GM dialogue, no published
/// dialogue and no quest for this player opens its own description page (10067 flags 0; the client reads the text
/// from <c>NPCDescription.dat</c> by the NPC key), as published NPCs already do. Before, nothing was sent and the
/// click looked dead. Seeded 1 (on); 0 = the old behaviour.
/// <para>
/// Family B(a) (one open carrying the quest page AND the function list) is NOT possible in the stock 2.51 client:
/// its talk-window builder (GodsWar.exe 0x5ace90) tests flags bit 0x200 first and, when set, draws only the
/// SYS_NPC_n function entries and returns; the quest lists (bits 0 and 1) are drawn only on the other branch, next
/// to the fixed services (sell 4, 0x20, 0x40, 0x80, 0x100, 0x400, 0x800). A real-client check of flags 0x203 showed
/// "Transmit" with no quests. So the quest page keeps priority; B needs option (b) or a client change.
/// </para>
/// </summary>
internal static class NpcIdleDescription
{
    public const string Key = "npc.idle_description";

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(Key, "NPC services", "NPCs with nothing for you show their text", "0/1",
            ServerRateKind.Absolute, 1m, 0m, 1m, 1m, 30,
            "Game/GameClientHandler.NpcIdleDescription.cs, Game/GameClientHandler.NpcDialogOpen.cs",
            "Lets NPCs with nothing for you answer a click. On: a quest giver with no quest at your level, or a " +
            "story NPC with nothing to offer, opens its own description page. Off: those NPCs do not answer at all."),
    ];

    public static bool On => ServerRates.Current.Absolute(Key) == 1;

    /// <summary>
    /// Whether the NPC was placed by the GM layer (gm_npc_spawns) on its own map. Those NPCs carry no published
    /// dialogue route, which is why they used to fall through to "sent nothing".
    /// </summary>
    public static bool IsGmPlaced(short mapId, string npcKey) =>
        GmNpcOverrideCatalog.Current.SpawnsFor(mapId).Any(spawn =>
            spawn.Enabled && string.Equals(spawn.NpcKey, npcKey, StringComparison.Ordinal));
}
