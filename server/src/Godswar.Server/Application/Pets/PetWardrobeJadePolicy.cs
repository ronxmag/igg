using Godswar.Server.Application.Rates;
using Godswar.Server.State;

namespace Godswar.Server.Application.Pets;

/// <summary>
/// WARDROBE-JADES (the admin, console bt2 o1, 28 Nov 2026): hot switches for the Tool-cell Wardrobe Jades.
/// </summary>
/// <remarks>
/// <para>Both must be on for a session to see the feature: <c>pet.wardrobe_jades</c> = 1 and a non-zero
/// <c>pet.wardrobe_min_build</c> at or below the session's login build (twice patch.vn, as the login sends it;
/// client 1.5.14 = release 25 = 4108050 if it ships as the next release). A client below the build, or one whose
/// build the game server does not know, never receives Tool-cell (slot 13) item data, has no Pet Manager trade
/// button and cannot equip into the Tool cell: its 1.5.13 item file has no Wardrobe Jades.</para>
/// <para>Switching off hides the borrowed look at the next redraw and refuses new trades and equips. Taking a jade
/// out of the Tool cell always works, so no item is ever stuck.</para>
/// </remarks>
internal static class PetWardrobeJadePolicy
{
    public const string SwitchKey = "pet.wardrobe_jades";
    public const string MinimumBuildKey = "pet.wardrobe_min_build";
    public const uint ExpectedClientBuild = 4_108_050; // 1.5.14 = channel release 25 (2 x (2054000 + 25))
    private const string Category = "Items and NPC features";

    /// <summary>The switch alone: the look is drawn for every viewer (old clients know all 45 species).</summary>
    public static bool IsEnabled => ServerRates.Current.Absolute(SwitchKey) == 1m;

    /// <summary>
    /// Whether this session's client has the Wardrobe Jade items, so Tool-cell (slot 13) data may be sent to it.
    /// Independent of the switch: with the switch off a jade already in the Tool cell stays visible and can be taken out.
    /// </summary>
    public static bool ClientCanShow(uint? clientBuild)
    {
        var minimum = ServerRates.Current.Absolute(MinimumBuildKey);
        return minimum > 0 && clientBuild is { } build && build >= minimum;
    }

    /// <summary>Whether this session may trade or equip Wardrobe Jades now: the switch and a client that can show them.</summary>
    public static bool ClientSupports(uint? clientBuild)
    {
        var rates = ServerRates.Current; // one snapshot for the whole decision
        if (rates.Absolute(SwitchKey) != 1m)
        {
            return false;
        }
        var minimum = rates.Absolute(MinimumBuildKey);
        return minimum > 0 && clientBuild is { } build && build >= minimum;
    }

    // Literal texts: editor/data/rate_text.json carries the same words (tests/test_help_text_unit.py).
    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(SwitchKey, Category, "Wardrobe Jades (pet look from the Tool cell)", "on/off", ServerRateKind.Absolute,
            0m, 0m, 1m, 1m, 96, "Application/Pets/PetWardrobeJadePolicy.cs",
            "1 = a Wardrobe Jade in the bag's Tool cell makes the owner's summoned pet look like that species (its " +
            "real kind, skills and stats stay), and the Pet Manager trades a Magic Jade for a Wardrobe Jade 1:1. " +
            "0 = no borrowed looks, no trades and no new jades in the Tool cell (taking one out still works). " +
            "Also needs 'Wardrobe Jades: lowest client build'. Takes effect at the next redraw."),
        new(MinimumBuildKey, Category, "Wardrobe Jades: lowest client build", "build", ServerRateKind.Absolute,
            0m, 0m, 4_294_967_295m, 1m, 97, "Application/Pets/PetWardrobeJadePolicy.cs",
            "0 = off: no client gets Wardrobe Jades. Otherwise the lowest client build (twice patch.vn, as the " +
            "login sends it) that has the Wardrobe Jade items and the Pet Manager page; 1.5.14 is 4108050 if it " +
            "ships as release 25. Older clients, and clients whose build the server does not know, get no " +
            "Tool-cell data and no trade button. Read at login and at each action.")
    ];
}
