namespace Godswar.Server.Domain.World.Content;

/// <summary>
/// WARDROBE-JADES (the admin bt2 o1): the Pet Manager's "Trade for a Wardrobe Jade" page. It copies the stock Change
/// Appearance shape (root 8 -> text + item-control page 113, A1 sends root 8 with argument 0 = 0 and argument 6 =
/// bagPage * 100 + pageSlot). The client side is NpcFunPet.lua in client 1.5.14 (root 12 at Index 1, page 170 at
/// Index 2, results 171-174 at Index 3); none of these sub-ids is used by the 1.5.13 Lua.
/// </summary>
internal static partial class PetManagerProtocol
{
    public const int WardrobeTradeMenuSubId = 12;
    public const int WardrobeTradeDescriptionSubId = 170;
    public const int WardrobeTradeSucceededResultSubId = 171;
    public const int WardrobeTradeMissingJadeResultSubId = 172;
    public const int WardrobeTradeBagFullResultSubId = 173;
    public const int WardrobeTradeUnavailableResultSubId = 174;

    /// <summary>The root menu with the trade button, only for a client whose build has the page.</summary>
    public static int[] MenuWithWardrobeTrade(IReadOnlyList<int> menu, bool clientSupports)
    {
        ArgumentNullException.ThrowIfNull(menu);
        return clientSupports && !menu.Contains(WardrobeTradeMenuSubId)
            ? [.. menu, WardrobeTradeMenuSubId]
            : menu.Where(static subId => subId != WardrobeTradeMenuSubId).ToArray();
    }

    /// <summary>The trade confirmation: the Change Appearance frame shape under root 12.</summary>
    public static bool TryResolveWardrobeTradeMutation(
        int dialogIndex,
        int subId,
        IReadOnlyList<int> arguments,
        out int absoluteBagSlot)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        absoluteBagSlot = -1;
        if (subId != WardrobeTradeMenuSubId)
        {
            return false;
        }
        // Same validation as the stock page, with the sub-id it expects swapped in.
        return TryResolveAppearanceChangeMutation(
            dialogIndex,
            AppearanceChangeMenuSubId,
            arguments,
            out absoluteBagSlot);
    }
}
