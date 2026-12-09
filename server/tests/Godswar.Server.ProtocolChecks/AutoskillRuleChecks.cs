using System.Globalization;
using System.Text.Json;
using Godswar.Server.Application.Operators;
using Godswar.Server.Application.Talents;

namespace Godswar.Server.ProtocolChecks;

// AUTOSKILL-TALENTS (the admin 27 Nov as1/as2): /autoskill must decide exactly as the editor's Auto-skill. The editor
// computed every case in editor/tests/fixtures/autoskill_talent_vectors.json (talent builds over the real published
// talents at several levels, point totals, cost.talent rates and existing ranks; skill plans over the real published
// skills and books, autoskill_content.json); the server's pure planners must give the same ranks, points and skill
// rows. Also: the GM power cmd.autoskill exists.
internal static class AutoskillRuleChecks
{
    public const string CheckName =
        "Auto-skill: the server's talent and skill plans equal the editor's golden vectors; cmd.autoskill is a GM power";

    public static Task RunAsync()
    {
        var root = FindRepositoryRoot();
        var fixtures = Path.Combine(root, "..", "editor", "tests", "fixtures"); // root = server/ (GodswarServer.sln)
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtures, "autoskill_talent_vectors.json")));
        using var content = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtures, "autoskill_content.json")));
        var v = vectors.RootElement;
        Check.Equal(AutoskillTalentRule.Name, v.GetProperty("rule").GetString(), "rule name = the editor's rule file");

        var talents = new Dictionary<int, List<AutoskillTalentDefinition>>();
        for (var profession = 0; profession < 4; profession++)
        {
            var rows = v.GetProperty("talents").GetProperty(profession.ToString(CultureInfo.InvariantCulture))
                .EnumerateArray()
                .Select(static t => (Talent: new AutoskillTalentDefinition(
                    t.GetProperty("id").GetInt32(),
                    t.GetProperty("name").GetString()!,
                    t.GetProperty("effect").GetString()!,
                    decimal.Parse(t.GetProperty("value").GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture),
                    t.GetProperty("prefix").GetInt32(),
                    t.GetProperty("prefix_rank").GetInt32(),
                    t.GetProperty("total_rank").GetInt32()), Order: t.GetProperty("order").GetInt32()))
                .ToList();
            // the server's load order (tree order, Champions their 18) = the editor's talents_for order
            var shuffled = rows.OrderByDescending(static r => r.Talent.Id).ToList();
            var ordered = AutoskillTalentPlanner.LoadOrder(profession, shuffled, static r => r.Talent.Id, static r => r.Order)
                .Select(static r => r.Talent.Id).ToArray();
            var expectedOrder = v.GetProperty("talent_order").GetProperty(profession.ToString(CultureInfo.InvariantCulture))
                .EnumerateArray().Select(static e => e.GetInt32()).ToArray();
            Check.True(ordered.SequenceEqual(expectedOrder), $"class {profession}: talent load order");
            talents[profession] = rows.Select(static r => r.Talent).ToList();
        }

        var cases = 0;
        foreach (var c in v.GetProperty("talent_cases").EnumerateArray())
        {
            var profession = c.GetProperty("profession").GetInt32();
            var level = c.GetProperty("level").GetInt32();
            var points = c.GetProperty("points").GetInt64();
            var rate = decimal.Parse(c.GetProperty("rate").GetString()!, CultureInfo.InvariantCulture);
            var ranks = c.GetProperty("ranks").EnumerateObject()
                .ToDictionary(static p => int.Parse(p.Name, CultureInfo.InvariantCulture), static p => p.Value.GetInt32());
            var plan = AutoskillTalentPlanner.Plan(profession, level, points, talents[profession], ranks, rank => Rated(rank, rate));
            var expect = c.GetProperty("expect");
            var label = $"class {profession} Lv {level} points {points} rate {rate}";
            Check.Equal(expect.GetProperty("spent").GetInt64(), plan.Spent, label + ": spent");
            Check.Equal(expect.GetProperty("left").GetInt32(), plan.Left, label + ": left");
            var expectedRanks = expect.GetProperty("ranks").EnumerateObject()
                .ToDictionary(static p => int.Parse(p.Name, CultureInfo.InvariantCulture), static p => p.Value.GetInt32());
            Check.Equal(expectedRanks.Count, plan.Ranks.Count, label + ": talent count");
            foreach (var (id, rank) in expectedRanks)
            {
                Check.Equal(rank, plan.Ranks[id], $"{label}: talent {id}");
            }

            cases++;
        }

        Check.True(cases > 400, "the talent vectors are all there");

        var c2 = content.RootElement;
        var skills = c2.GetProperty("skills").EnumerateArray().Select(static s => new AutoskillSkillDefinition(
            s.GetProperty("id").GetInt32(),
            s.GetProperty("base").ValueKind == JsonValueKind.String ? s.GetProperty("base").GetString() : null,
            s.GetProperty("level").ValueKind == JsonValueKind.Number ? s.GetProperty("level").GetInt32() : 0,
            s.GetProperty("classes").EnumerateArray().Select(static x => x.ValueKind == JsonValueKind.String
                ? int.Parse(x.GetString()!, CultureInfo.InvariantCulture) : x.GetInt32()).ToArray(),
            s.GetProperty("minlv").ValueKind == JsonValueKind.Number ? s.GetProperty("minlv").GetInt32() : 1,
            s.GetProperty("maxlv").ValueKind == JsonValueKind.Number ? s.GetProperty("maxlv").GetInt32() : null)).ToList();
        var books = c2.GetProperty("books").EnumerateArray().Select(static b =>
        {
            var camp = b.GetProperty("camp");
            int? value = camp.ValueKind switch
            {
                JsonValueKind.Number => camp.GetInt32(),
                JsonValueKind.String when camp.GetString() is { Length: > 0 } text && text != "-1" =>
                    int.Parse(text, CultureInfo.InvariantCulture),
                _ => null
            };
            return new AutoskillSkillBook(b.GetProperty("skill").GetInt32(), value);
        }).ToList();
        var skillCases = 0;
        foreach (var c in v.GetProperty("skill_cases").EnumerateArray())
        {
            var profession = c.GetProperty("profession").GetInt32();
            var camp = c.GetProperty("camp").GetInt32();
            var level = c.GetProperty("level").GetInt32();
            var have = c.GetProperty("skills").EnumerateArray().Select(static x => x.GetInt32()).ToList();
            var plan = AutoskillSkillPlanner.Plan(profession, camp, level, skills, books, have);
            var expect = c.GetProperty("expect");
            var label = $"skills class {profession} camp {camp} Lv {level} [{string.Join(",", have)}]";
            Check.True(expect.GetProperty("after").EnumerateArray().Select(static x => x.GetInt32()).SequenceEqual(plan.After),
                label + ": after");
            var expectedChanges = expect.GetProperty("changes").EnumerateArray()
                .Select(static x => $"{string.Join(",", x.GetProperty("family").EnumerateArray().Select(static f => f.GetInt32()))}->" +
                                    $"{x.GetProperty("to").GetInt32()}@{x.GetProperty("level").GetInt32()}")
                .Order(StringComparer.Ordinal).ToArray();
            var actualChanges = plan.Changes
                .Select(static x => $"{string.Join(",", x.FamilyIds.Order())}->{x.ToId}@{x.ToLevel}")
                .Order(StringComparer.Ordinal).ToArray();
            Check.True(expectedChanges.SequenceEqual(actualChanges), label + ": changes");
            skillCases++;
        }

        Check.True(skillCases > 200, "the skill vectors are all there");
        Check.True(GmPowerPolicy.IsKnown("cmd.autoskill"), "cmd.autoskill is a GM power");
        Check.Equal("cmd.autoskill", GmPowerPolicy.CommandKey("/autoskill"), "/autoskill is switched by cmd.autoskill");
        return Task.CompletedTask;
    }

    // ServerRates.Multiply(cost.talent, stock) with an explicit rate (TalentProgression.CalculateUpgradeCost).
    private static int Rated(int rank, decimal rate)
    {
        var stock = TalentProgression.CalculateStockUpgradeCost(rank);
        if (rate == 1m || stock <= 0)
        {
            return stock;
        }

        var scaled = decimal.Truncate(stock * rate);
        return scaled <= 0 ? 0 : scaled >= int.MaxValue ? int.MaxValue : (int)scaled;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "GodswarServer.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
