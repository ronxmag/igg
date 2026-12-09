using System.Security.Cryptography;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;

namespace Godswar.Server.Application.World.Content;

/// <summary>
/// ENDGAME (the admin 26 Nov, trimmed 27 Nov on his console answer ei7: "too many rewards; small rewards per mini boss
/// clear; a third of what you proposed; all rewards bound"): the Isles of the Titans' end-game drops, rolled in code
/// per death (outside the loot table, like MedalLootRule / SanctumGemLootRule; own salt, so independent of them and of
/// the table). Only the three Titan lords (mini-bosses) and Leonidas drop them; normals and elites keep only their
/// loot-table drops. The whole reward is the <see cref="Table"/> below: one line = item, quantity, chance in basis
/// points (10000 = always), so a tuner edits numbers in one place. Lines for the same item on one corpse add up to one
/// row. <see cref="ExpectedPerClear"/> sums a whole run (3 lords + Leonidas), and the checks hold every difficulty
/// within a few percent of a third of the old proposal (Development/endgame-instance-2026-11-26/DESIGN.md section 6;
/// before/after in docs/evidence/titans-rewards/README.md). Every drop on the Isles is BOUND on pickup (see the
/// registry's MonsterLoot path). Every quantity is far under the 99 stack cap; a corpse gets at most 6 extras.
/// Switch titans.drops (in TitanIslesPolicy, default 1).
/// </summary>
internal static class TitanIslesLoot
{
    public const uint ValourLaurel = 4900;
    public const uint AetherCrest = 4901;
    public const uint InsigniaIV = 14073;
    public const uint GoldenGem = 4259;
    public static readonly uint[] Radiant = [4902, 4903, 4904, 4905];
    public static readonly uint[] Primal = [4906, 4907, 4908, 4909];
    public static readonly uint[] Olympian = [4910, 4911, 4912, 4913];

    /// <summary>What a line pays. The three gem tiers pick one of their four colours per death.</summary>
    public enum Kind { Laurel, Crest, Insignia, GoldenGem, Radiant, Primal, Olympian }

    /// <summary>One reward line: <paramref name="Quantity"/> of <paramref name="Kind"/> with a chance in basis points.</summary>
    public readonly record struct Line(Kind Kind, int Quantity, int ChanceBasisPoints = 10_000);

    /// <summary>The corpses that pay: each of the three lords (a small fixed reward) and Leonidas (the rest).</summary>
    public enum Source { MiniBoss, EndBoss }

    private const int Always = 10_000;

    /// <summary>
    /// THE TUNING TABLE (per difficulty tier 1 Trial / 2 Ordeal / 3 Apotheosis). Expected per clear is
    /// 3 x MiniBoss + EndBoss (<see cref="ExpectedPerClear"/>). Third-of-proposal targets (Laurel / Crest / Insignia IV /
    /// Golden Gem / Radiant / Primal / Olympian): Trial 8.33 / 0 / 0.33 / 0.083 / 0.093 / 0 / 0;
    /// Ordeal 11.67 / 5.53 / 0.67 / 0.167 / 0.563 / 0.333 / 0; Apotheosis 13.33 / 8.37 / 1 / 0.333 / 1.01 / 0.833 / 0.0167.
    /// </summary>
    private static readonly Dictionary<(int Tier, Source Source), Line[]> Table = new()
    {
        // Trial
        [(1, Source.MiniBoss)] = [new(Kind.Laurel, 2), new(Kind.Radiant, 1, 300)],
        [(1, Source.EndBoss)] = [new(Kind.Laurel, 2), new(Kind.Laurel, 1, 3_333), new(Kind.Insignia, 1, 3_333),
            new(Kind.GoldenGem, 1, 833)],
        // Ordeal
        [(2, Source.MiniBoss)] = [new(Kind.Laurel, 3), new(Kind.Crest, 1), new(Kind.Radiant, 1, 1_900)],
        [(2, Source.EndBoss)] = [new(Kind.Laurel, 3), new(Kind.Crest, 2), new(Kind.Crest, 1, 5_333),
            new(Kind.Insignia, 1, 6_667), new(Kind.GoldenGem, 1, 1_667), new(Kind.Primal, 1, 3_333)],
        // Apotheosis
        [(3, Source.MiniBoss)] = [new(Kind.Laurel, 3), new(Kind.Crest, 2), new(Kind.Radiant, 1, 3_333)],
        [(3, Source.EndBoss)] = [new(Kind.Laurel, 4), new(Kind.Crest, 2), new(Kind.Crest, 1, 3_667),
            new(Kind.Insignia, 1, Always), new(Kind.GoldenGem, 1, 3_333), new(Kind.Primal, 1, 8_333),
            new(Kind.Olympian, 1, 167)],
    };

    /// <summary>The number of Titan lords on a run (they each pay the MiniBoss line).</summary>
    public const int MiniBossCount = 3;

    public static IReadOnlyList<Line> LinesFor(int tier, Source source) =>
        Table.TryGetValue((tier, source), out var lines) ? lines : [];

    /// <summary>Expected quantity of every kind from one clear: 3 lords + Leonidas (no luck, no stack cap).</summary>
    public static IReadOnlyDictionary<Kind, double> ExpectedPerClear(int tier)
    {
        var totals = new Dictionary<Kind, double>();
        void Sum(Source source, int times)
        {
            foreach (var line in LinesFor(tier, source))
            {
                totals[line.Kind] = totals.GetValueOrDefault(line.Kind) +
                    times * line.Quantity * line.ChanceBasisPoints / (double)Always;
            }
        }
        Sum(Source.MiniBoss, MiniBossCount);
        Sum(Source.EndBoss, 1);
        return totals;
    }

    public static IReadOnlyList<(uint ItemId, int Quantity)> Roll(CapturedMonsterSpawn monster, int tier, Guid deathEventId)
    {
        if (deathEventId == Guid.Empty || monster.MapId != TitanIslesPolicy.MapId || tier is < 1 or > 3)
        {
            return [];
        }

        var key = monster.TemplateKey;
        var source = TitanIslesPolicy.IsBoss(key) ? Source.EndBoss
            : TitanIslesPolicy.IsMiniBoss(key) ? Source.MiniBoss
            : (Source?)null;
        if (source is null)
        {
            return []; // normals and elites: loot table only
        }

        Span<byte> input = stackalloc byte[24];
        deathEventId.TryWriteBytes(input[..16]);
        "Titans71"u8.CopyTo(input[16..]); // own salt
        var hash = SHA256.HashData(input);
        var colour = (int)(BitConverter.ToUInt32(hash, 28) % 4);
        var lines = LinesFor(tier, source.Value);
        var quantities = new Dictionary<Kind, int>();
        for (var slot = 0; slot < lines.Count; slot++)
        {
            var line = lines[slot];
            // Slots 0-6 read distinct hash words (bytes 0-27); bytes 28-31 pick the gem colour.
            if (line.ChanceBasisPoints >= Always || BitConverter.ToUInt32(hash, (slot % 7) * 4) % 10_000 < line.ChanceBasisPoints)
            {
                quantities[line.Kind] = quantities.GetValueOrDefault(line.Kind) + line.Quantity;
            }
        }

        var drops = new List<(uint, int)>(6);
        foreach (var (kind, quantity) in quantities)
        {
            var item = kind switch
            {
                Kind.Laurel => ValourLaurel,
                Kind.Crest => AetherCrest,
                Kind.Insignia => InsigniaIV,
                Kind.GoldenGem => GoldenGem,
                Kind.Radiant => Radiant[colour],
                Kind.Primal => Primal[colour],
                _ => Olympian[colour]
            };
            drops.Add((item, Math.Min(quantity, 99)));
        }
        return drops;
    }
}
