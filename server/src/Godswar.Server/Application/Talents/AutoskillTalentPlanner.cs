namespace Godswar.Server.Application.Talents;

// AUTOSKILL-TALENTS (the admin 27 Nov as1/as2): the talent half of "Auto-skill (best for class)", the same rule as the
// editor's editor/modules/_autoskill_talents.py (read its docstring for the sources). The weights and the cap are
// AutoskillTalentRule.g.cs, generated from editor/modules/skills_data/autoskill_talents.json; both implementations
// replay the golden vectors editor/tests/fixtures/autoskill_talent_vectors.json (ProtocolCheck AutoskillRuleChecks).
// Pure: no database. Integer arithmetic only, so it decides exactly as the editor does.

internal sealed record AutoskillTalentDefinition(
    int Id,
    string Name,
    string Effect,
    decimal Value,
    int PrefixId,
    int PrefixRank,
    int TotalRank);

internal sealed record AutoskillTalentStep(
    int TalentId,
    string Name,
    int FromRank,
    int ToRank,
    long Cost);

internal sealed record AutoskillTalentPlan(
    IReadOnlyDictionary<int, int> Ranks,
    IReadOnlyList<AutoskillTalentStep> Changes,
    long Spent,
    int Left);

internal static class AutoskillTalentPlanner
{
    // The 18 talents a Champion loads, in the order the login TalentsQuery sends them
    // (PostgresCharacterSnapshotReader.Progression.cs; the editor's skills.CHAMPION_TALENTS).
    public static readonly int[] ChampionTalents =
        [64, 59, 61, 65, 51, 55, 62, 67, 50, 53, 56, 63, 66, 52, 54, 58, 60, 57];

    /// <summary>The class's loaded talents in load order (TalentsQuery: tree order then id; Champions their 18).</summary>
    public static IReadOnlyList<T> LoadOrder<T>(
        int profession,
        IEnumerable<T> classTalents,
        Func<T, int> id,
        Func<T, int> treeOrder)
    {
        var rows = classTalents.ToList();
        if (profession == 1)
        {
            var byId = rows.ToDictionary(id);
            return ChampionTalents.Where(byId.ContainsKey).Select(i => byId[i]).ToList();
        }

        return rows.OrderBy(treeOrder).ThenBy(id).ToList();
    }

    public static long Micro(decimal value) =>
        (long)decimal.Round(value * 1_000_000m, MidpointRounding.ToEven);

    /// <summary>weight(effect) x (1000 x value / the class's largest value of that effect), 0 = never bought.</summary>
    public static IReadOnlyDictionary<int, long> PerRankValues(
        int profession,
        IReadOnlyList<AutoskillTalentDefinition> talents)
    {
        var top = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var talent in talents)
        {
            top[talent.Effect] = Math.Max(
                top.GetValueOrDefault(talent.Effect),
                Micro(talent.Value));
        }

        var values = new Dictionary<int, long>();
        foreach (var talent in talents)
        {
            var weight = AutoskillTalentRule.Weight(profession, talent.Effect);
            var max = top.GetValueOrDefault(talent.Effect);
            values[talent.Id] = weight > 0 && max > 0
                ? weight * (1000L * Micro(talent.Value) / max)
                : 0;
        }

        return values;
    }

    public static int EffectiveGain(int rank) =>
        TalentProgression.CalculateEffectiveRankValue(rank + 1) -
        TalentProgression.CalculateEffectiveRankValue(rank);

    /// <param name="cost">The rated price of one step from a rank (TalentProgression.CalculateUpgradeCost).</param>
    public static AutoskillTalentPlan Plan(
        int profession,
        int level,
        long points,
        IReadOnlyList<AutoskillTalentDefinition> talents,
        IReadOnlyDictionary<int, int> ranks,
        Func<int, int> cost)
    {
        ArgumentNullException.ThrowIfNull(talents);
        ArgumentNullException.ThrowIfNull(ranks);
        ArgumentNullException.ThrowIfNull(cost);
        var cap = Math.Min(AutoskillTalentRule.ClientCap, TalentProgression.RankCap);
        var start = Math.Max(0, points);
        var left = start;
        var values = PerRankValues(profession, talents);
        var current = new Dictionary<int, int>();
        foreach (var talent in talents)
        {
            current[talent.Id] = Math.Max(0, ranks.GetValueOrDefault(talent.Id));
        }

        var before = new Dictionary<int, int>(current);
        while (true)
        {
            var bestIndex = -1;
            long bestGain = 0;
            long bestCost = 0;
            var total = current.Values.Sum(static r => (long)r);
            for (var index = 0; index < talents.Count; index++)
            {
                var talent = talents[index];
                var rank = current[talent.Id];
                if (values[talent.Id] <= 0 ||
                    rank >= cap ||
                    level < TalentProgression.CalculateRequiredPlayerLevel(rank))
                {
                    continue;
                }

                if (talent.PrefixRank > 0 &&
                    talent.PrefixId != talent.Id &&
                    current.GetValueOrDefault(talent.PrefixId) < talent.PrefixRank)
                {
                    continue;
                }

                if (total < talent.TotalRank)
                {
                    continue;
                }

                long stepCost = cost(rank);
                if (stepCost > left)
                {
                    continue;
                }

                var gain = values[talent.Id] * EffectiveGain(rank);
                if (bestIndex < 0 || Better(gain, stepCost, bestGain, bestCost))
                {
                    bestIndex = index;
                    bestGain = gain;
                    bestCost = stepCost;
                }
            }

            if (bestIndex < 0)
            {
                break;
            }

            current[talents[bestIndex].Id]++;
            left -= bestCost;
        }

        var changes = new List<AutoskillTalentStep>();
        foreach (var talent in talents)
        {
            var from = before[talent.Id];
            var to = current[talent.Id];
            if (from == to)
            {
                continue;
            }

            long spent = 0;
            for (var rank = from; rank < to; rank++)
            {
                spent += cost(rank);
            }

            changes.Add(new AutoskillTalentStep(talent.Id, talent.Name, from, to, spent));
        }

        return new AutoskillTalentPlan(current, changes, start - left, checked((int)Math.Min(left, int.MaxValue)));
    }

    // gain/cost > bestGain/bestCost without division; a free step beats any paid one; equal keeps the first.
    private static bool Better(long gain, long cost, long bestGain, long bestCost)
    {
        if (cost == 0 || bestCost == 0)
        {
            return (cost == 0 && bestCost != 0) || (cost == 0 && bestCost == 0 && gain > bestGain);
        }

        return gain * bestCost > bestGain * cost;
    }
}
