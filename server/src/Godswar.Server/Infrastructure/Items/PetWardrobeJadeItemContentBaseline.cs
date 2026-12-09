using System.Globalization;
using System.Text.Json;
using Godswar.Server.State;

namespace Godswar.Server.Infrastructure.Items;

/// <summary>
/// WARDROBE-JADES: the 45 Wardrobe Jades (11150-11194, species 1-45), published as their own immutable
/// item-content family ("wardrobe-jades-v1", PostgresItemTemplateBaselinePublisher.WardrobeJades.cs).
/// Kind <c>create</c> + equipment slot 13 is the bag window's Fashion-tab Tool cell. The stats JSON is the
/// client 1.5.14 ItemBaseAttribute row field for field (Development/wardrobe-jades-2026-11-28/tools); it is the
/// stock Deer Horn (7000) shape without its Damage Absorption stat, with the Magic Jade icon.
/// </summary>
/// <remarks>
/// Overlap 1 (equipment never stacks; stack cap rule 99 is not touched). BindType 2 = the client's
/// "bind when equipped" prompt; the server binds the row when it reaches slot 13. No class or level limit.
/// </remarks>
internal static class PetWardrobeJadeItemContentBaseline
{
    public const string Texture = "./Localization/en_us/UI/Texture/Icon2.gwo";
    public const string Icon = PetMagicJadeItemContentBaseline.Icon;
    public const short EquipmentSlot = 13;
    public const string Description =
        "Place it in the Tool cell of your bag's Fashion tab and your summoned pet looks like a {0}. " +
        "Its own kind, skills and stats do not change. Take it out to see your pet again. " +
        "Bound once placed in the Tool cell.";

    public static IReadOnlyList<ItemTemplateSeed> ItemTemplates { get; } = Create();

    public static string NameKey(uint itemId) =>
        $"WardrobeJade{itemId.ToString(CultureInfo.InvariantCulture)}";

    public static string DisplayName(PetSpeciesDefinition species) =>
        PetWardrobeJadeCatalog.NamePrefix + species.DisplayName;

    private static IReadOnlyList<ItemTemplateSeed> Create()
    {
        var templates = PetSpeciesCatalog.All
            .OrderBy(static species => species.Type)
            .Select(Create)
            .ToArray();
        if (templates.Length != PetWardrobeJadeCatalog.SpeciesCount ||
            !templates.Select(static item => (uint)item.Id).SequenceEqual(
                Enumerable.Range((int)PetWardrobeJadeCatalog.FirstItemId, PetWardrobeJadeCatalog.SpeciesCount)
                    .Select(static id => (uint)id)))
        {
            throw new InvalidDataException("The Wardrobe Jade item identities are not contiguous.");
        }
        return templates;
    }

    private static ItemTemplateSeed Create(PetSpeciesDefinition species)
    {
        var itemId = PetWardrobeJadeCatalog.ItemIdFor(checked((short)species.Type));
        var stats = new Dictionary<string, string>
        {
            ["ID"] = itemId.ToString(CultureInfo.InvariantCulture),
            ["Type"] = PetWardrobeJadeCatalog.ItemKind,
            ["Texture"] = Texture,
            ["Icon"] = Icon,
            ["Random"] = "0",
            ["Distribution"] = "0,0",
            ["MainAttribute"] = "40,60,80,90,110,130,140,180",
            ["Money"] = "0",
            ["Overlap"] = "1",
            ["Equip"] = "1",
            ["SkillFlag"] = "12",
            ["Class"] = "0,1,2,3",
            ["PlayLv"] = "1,200",
            ["BindType"] = "2",
            ["Hair"] = "1",
            ["BaseFraction"] = "0,8,18,28,40,54,74,100,140,200",
            ["AppFraction"] = "10,13,16,20,24,28,32,40,50,60,80,100"
        };

        return new ItemTemplateSeed(
            checked((int)itemId),
            PetWardrobeJadeCatalog.ItemKind,
            NameKey(itemId),
            DisplayName(species),
            EquipmentSlot,
            ClassIds: [],
            MinLevel: null,
            MaxLevel: null,
            Hand: null,
            SkillFlag: null,
            Texture,
            Icon,
            JsonSerializer.Serialize(stats));
    }
}
