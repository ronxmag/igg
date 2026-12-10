namespace Godswar.Server.Application.Talents;

// AUTOSKILL-TALENTS (the admin 27 Nov as2): the skill half of "Auto-skill (best for class)" for the GM command /autoskill,
// the same rule as the editor's modules/skills.py autoskill_plan (CLASS-AUTOSKILL, docs/evidence/class-autoskill):
//  * a real skill of a character = a skill book teaches it, its class list has the character's class, and a book with
//    a Camp is for that faction only (MAXER-SKILLS: own capital and Lv 40 portals, Riding for all, no Portal: Newbie);
//  * a family (base name) is one chain of ranks; the target is the top rank whose book this level may read;
//  * never lowers: a family already above the target stays; duplicate rows of a family collapse to its top row;
//  * each changed family is written as exactly one row (what reading every book in order leaves behind).
// Pure: no database. The golden vectors editor/tests/fixtures/autoskill_talent_vectors.json hold the editor's answers.

internal sealed record AutoskillSkillDefinition(
    int Id,
    string? BaseName,
    int Level,
    IReadOnlyList<int> ClassIds,
    int MinLevel,
    int? MaxLevel);

/// <summary>One skill book: the skill it teaches and its item Camp (null = any faction).</summary>
internal sealed record AutoskillSkillBook(int SkillId, int? Camp);

internal sealed record AutoskillSkillChange(
    string Family,
    IReadOnlyList<int> FamilyIds,
    IReadOnlyList<int> FromIds,
    int ToId,
    int ToLevel);

internal sealed record AutoskillSkillPlan(
    IReadOnlyList<AutoskillSkillChange> Changes,
    IReadOnlyList<int> After);

internal static class AutoskillSkillPlanner
{
    public static AutoskillSkillPlan Plan(
        int profession,
        int camp,
        int level,
        IReadOnlyList<AutoskillSkillDefinition> skills,
        IReadOnlyList<AutoskillSkillBook> books,
        IReadOnlyCollection<int> currentSkillIds)
    {
        ArgumentNullException.ThrowIfNull(skills);
        ArgumentNullException.ThrowIfNull(books);
        ArgumentNullException.ThrowIfNull(currentSkillIds);

        // book_camps: null set = any camp; no books at all = only the class rule can be judged
        Dictionary<int, HashSet<int>?>? camps = null;
        if (books.Count > 0)
        {
            camps = [];
            foreach (var book in books)
            {
                if (book.Camp is null)
                {
                    camps[book.SkillId] = null;
                }
                else if (!camps.TryGetValue(book.SkillId, out var set) || set is not null)
                {
                    (camps[book.SkillId] = set ?? []).Add(book.Camp.Value);
                }
            }
        }

        var families = new Dictionary<string, List<AutoskillSkillDefinition>>(StringComparer.Ordinal);
        foreach (var skill in skills)
        {
            if (IsInvalid(skill, profession, camp, camps))
            {
                continue;
            }

            if (skill.ClassIds.Contains(profession))
            {
                var key = string.IsNullOrEmpty(skill.BaseName) ? $"skill {skill.Id}" : skill.BaseName;
                if (!families.TryGetValue(key, out var members))
                {
                    families[key] = members = [];
                }

                members.Add(skill);
            }
        }

        var have = currentSkillIds.ToHashSet();
        var changes = new List<AutoskillSkillChange>();
        foreach (var (family, unsorted) in families.OrderBy(static f => f.Key, StringComparer.Ordinal))
        {
            var members = unsorted.OrderBy(static s => s.Level).ThenBy(static s => s.Id).ToList();
            var ids = members.Select(static s => s.Id).ToList();
            var current = ids.Where(have.Contains).ToList();
            var usable = members.Where(s => s.MinLevel <= level && (s.MaxLevel is null || level <= s.MaxLevel)).ToList();
            var target = usable.Count > 0 ? usable[^1] : null;
            var topCurrent = current.Count > 0 ? current[^1] : (int?)null;
            AutoskillSkillDefinition next;
            if (target is null)
            {
                if (current.Count <= 1)
                {
                    continue;
                }

                next = members[ids.IndexOf(topCurrent!.Value)];
            }
            else if (topCurrent is { } top && ids.IndexOf(top) > ids.IndexOf(target.Id))
            {
                next = members[ids.IndexOf(top)];
            }
            else
            {
                next = target;
            }

            if (current.Count == 1 && current[0] == next.Id)
            {
                continue;
            }

            changes.Add(new AutoskillSkillChange(family, ids, current, next.Id, Math.Max(1, next.Level)));
        }

        var gone = changes.SelectMany(static c => c.FromIds).ToHashSet();
        var after = currentSkillIds.Where(id => !gone.Contains(id))
            .Concat(changes.Select(static c => c.ToId))
            .Distinct()
            .Order()
            .ToList();
        return new AutoskillSkillPlan(changes, after);
    }

    private static bool IsInvalid(
        AutoskillSkillDefinition skill,
        int profession,
        int camp,
        Dictionary<int, HashSet<int>?>? camps)
    {
        if (camps is null)
        {
            return skill.ClassIds.Count > 0 && !skill.ClassIds.Contains(profession);
        }

        if (!camps.TryGetValue(skill.Id, out var allowed))
        {
            return true;
        }

        if (skill.ClassIds.Count > 0 && !skill.ClassIds.Contains(profession))
        {
            return true;
        }

        return allowed is not null && !allowed.Contains(camp);
    }
}
