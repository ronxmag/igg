using Godswar.Server.Application.Rates;

namespace Godswar.Server.Game;

/// <summary>
/// NPC-QUESTS-ROW (NPC sweep family B, route a; Development/npc-sweep-2026-12-02/B-OPTIONS.md): an NPC that has a quest
/// for the player AND its own functions opens its function menu with one extra row, function 124 "Quests"
/// (client 1.5.16 text <c>SYS_NPC_124</c>); clicking that row sends the quest page. Today the quest page wins and the
/// menu disappears (Altar Envoy for Lv130-200 with quests 653-656 / 1653-1656, both Guild Quest Supervisors).
/// </summary>
/// <remarks>
/// <para>Needs client 1.5.16: its GodsWar.exe patch (0x4e0b43 <c>75 6c</c> -> <c>90 90</c>) makes every 10067 take the
/// server's current flags. The stock exe caches an NPC's flags at its first open for the whole session, so on an older
/// client the Quests row would only redraw the cached menu. Hence the gate is the client's login build.</para>
/// <para><c>npc.quests_row_min_build</c> = 0 (seeded): off for everyone, today's behaviour. Otherwise a session whose
/// login build (twice patch.vn) is at or above it gets the row; any other session (older build, or a build the game
/// server does not know) keeps today's quest page. Read at each open and each click, one rates snapshot each.</para>
/// </remarks>
internal static class NpcQuestsRow
{
    public const string MinimumBuildKey = "npc.quests_row_min_build";
    public const uint ExpectedClientBuild = 4_108_054; // 1.5.16 = channel release 27 (2 x (2054000 + 27))

    /// <summary>The function number of the extra row; the client labels it from <c>SYS_NPC_124</c>.</summary>
    public const int QuestsFunction = 124;

    // Literal texts: editor/data/rate_text.json carries the same words (tests/test_help_text_unit.py).
    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(MinimumBuildKey, "NPC services", "Quests row in NPC menus: lowest client build", "build",
            ServerRateKind.Absolute, 0m, 0m, 4_294_967_295m, 1m, 31,
            "Game/GameClientHandler.NpcQuestsRow.cs, Game/GameClientHandler.NpcDialogOpen.cs",
            "0 = off: an NPC that has a quest for you shows only its quest page and hides its own services. " +
            "Otherwise the lowest client build (twice patch.vn, as the login sends it) that redraws an NPC window " +
            "on every click; 1.5.16 is 4108054 if it ships as release 27. Those clients see the NPC's own menu with " +
            "an extra Quests row (the Altar Envoy, the Guild Quest Supervisors). Read at each NPC click."),
    ];

    /// <summary>Whether this session's client gets the Quests row: a non-zero gate at or below its login build.</summary>
    public static bool ClientSupports(uint? clientBuild)
    {
        var minimum = ServerRates.Current.Absolute(MinimumBuildKey); // one snapshot read
        return minimum > 0 && clientBuild is { } build && build >= minimum;
    }
}
