using System.Security.Cryptography;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;

namespace Godswar.Server.Application.World.Content;

/// <summary>
/// HEMLOCK (the admin 28 Nov, plan approved by the lead): Hemlock Island's boss rewards, rolled in code per death (outside
/// the loot table, like TitanIslesLoot; own salt). "Isles a third" style: only the two mini-bosses (a small fixed
/// reward each) and the Hemlock Hydra (the rest) pay them; normals and elites keep only their loot-table drops. No
/// Valour Laurels or Aether Crests. Every drop on Hemlock Island is BOUND on pickup (the registry's MonsterLoot path).
/// Every quantity is far under the 99 stack cap; Holy Boxes stack to 1, so each is its own corpse row.
/// A Hydra corpse gets at most 7 extras (box, key, one gem colour, two Holy Boxes, one Talent Stone kind, one dust kind),
/// a mini-boss 2; the boss loot table is held to 4 rows (x drop.max_items 2) so 8 + 7 stays under the 16-drop corpse.
/// Switch hemlock.drops (HemlockIslePolicy, default 1).
/// </summary>
internal static class HemlockIsleLoot
{
    public const uint RarePandoraBox = 4413;
    public const uint PandoraBoxKey = 4422;
    /// <summary>Level 4 Sapphire Pieces, Level 4 Emerald Pieces (the client's only Level 4 piece items).</summary>
    public static readonly uint[] Level4GemPieces = [4214, 4224];
    public static readonly uint[] HolyBoxes = [9021, 9022];     // Holy Box II, Holy Box III (stack 1)
    public static readonly uint[] TalentStones = [4180, 4181];  // Talent Stone 1, Talent Stone 2
    /// <summary>The 21 Holy Stone dusts 9900-9921 (9909 does not exist).</summary>
    public static readonly uint[] Dusts =
        [9900, 9901, 9902, 9903, 9904, 9905, 9906, 9907, 9908, 9910, 9911, 9912, 9913, 9914, 9915, 9916, 9917, 9918,
         9919, 9920, 9921];

    public const int MaximumExtras = 7;

    /// <summary>Expected items per clear (2 mini-bosses + the Hydra): the README table and the checks read this.</summary>
    public static IReadOnlyDictionary<string, int> PerClear { get; } = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["Rare Pandora Box"] = 1,
        ["Pandora's Box Key"] = 1,
        ["Level 4 gem piece"] = 2 * 1 + 3,
        ["Holy Box II/III"] = 2,
        ["Talent Stone 1/2"] = 2,
        ["Dust"] = 2 * 1 + 3,
    };

    public static IReadOnlyList<(uint ItemId, int Quantity)> Roll(CapturedMonsterSpawn monster, Guid deathEventId)
    {
        if (deathEventId == Guid.Empty || monster.MapId != HemlockIslePolicy.MapId)
        {
            return [];
        }

        var key = monster.TemplateKey;
        var boss = HemlockIslePolicy.IsBoss(key);
        if (!boss && !HemlockIslePolicy.IsMiniBoss(key))
        {
            return []; // normals and elites: loot table only
        }

        Span<byte> input = stackalloc byte[24];
        deathEventId.TryWriteBytes(input[..16]);
        "Hemlock4"u8.CopyTo(input[16..]); // own salt
        var hash = SHA256.HashData(input);
        uint Word(int index) => BitConverter.ToUInt32(hash, index * 4);
        uint Pick(uint[] items, int index) => items[(int)(Word(index) % (uint)items.Length)];

        if (!boss)
        {
            // A mini-boss: one Level 4 gem piece and one dust.
            return [(Pick(Level4GemPieces, 0), 1), (Pick(Dusts, 1), 1)];
        }

        return
        [
            (RarePandoraBox, 1),
            (PandoraBoxKey, 1),
            (Pick(Level4GemPieces, 0), 3),
            (Pick(HolyBoxes, 1), 1),
            (Pick(HolyBoxes, 2), 1),
            (Pick(TalentStones, 3), 2),
            (Pick(Dusts, 4), 3),
        ];
    }
}
