using Godswar.Server.Domain.World.Content;

namespace Godswar.Server.Packets;

internal static partial class PacketBuilder
{
    // GIFTCHAIN (the admin 2026-11-25, console eo7b: "also have in mall and bgold mall"). The B-Gold Shop (Sparta_068 /
    // Athens_068, the retail "B-Gold Item Mall", IGG guide acid=101) sells the Parcel Stone (4103) as the last listing
    // of its consumables tab (category 1, listing 32). Price 2,999 B-Gold: the captured B-Gold shelf charges the Item
    // Mall's Gold price 1:1 for 94 of the 104 items both sell (9 cost more, 1 less: 9022 at 230 against 250), and the
    // Item Mall sells the stone for 2,999 Gold (captured catalog, category 1). Appended to the COMPILED shelf, so the
    // editor's compiled view lists it and an editor override seeded from that view keeps it; a saved editor override
    // still replaces the whole shelf, as for every shop. The record is the shelf's own plain bound record (bound 1,
    // currency byte 4 = B-Gold from the frame), so the purchase lookup reads the same bytes the window shows.
    internal const uint ParcelStoneItemId = 4103;
    internal const byte BindingGoldShopParcelStoneCategory = 1;
    internal const uint BindingGoldShopParcelStonePrice = 2_999;

    private static readonly Lazy<byte[]> BindingGoldShopCatalogWithParcelStone = new(
        () => AppendSteedShelfListing(BindingGoldShopCatalog.Value, BindingGoldShopParcelStoneCategory,
            ParcelStoneItemId, BindingGoldShopParcelStonePrice));
}
