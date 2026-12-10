using Godswar.Server.Application.Pets;

namespace Godswar.Server.State;

/// <summary>
/// PET-MARK (8 Dec 2026): the "Mark" learned skills (Pet_Skill.xml effects
/// 43-48, families 430-480: Agility, Strength, Accuracy, Technique, Wisdom,
/// Luck I-III) add flat Savvy to the pet's own stat at the current rank step.
/// The value joins the effective Savvy used by owner Merge, like Soul
/// Contract, and is never written into the raw Basic/Added stat rows, so
/// pet-to-pet Merge keeps ignoring it.
/// </summary>
internal static class PetMarkSavvyPolicy
{
    public const int FirstEffect = 43;
    public const int LastEffect = 48;
    public const int FirstFamilyType = 430;
    public const int LastFamilyType = 480;

    public static bool IsMarkEffect(int effect) =>
        effect is >= FirstEffect and <= LastEffect;

    /// <summary>Adds one active Mark skill's value to the running vector.</summary>
    public static PetSavvy Add(PetSavvy total, int effect, decimal value)
    {
        if (value < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }
        return effect switch
        {
            43 => total with { Agility = total.Agility + value },
            44 => total with { Strength = total.Strength + value },
            45 => total with { Accuracy = total.Accuracy + value },
            46 => total with { Technique = total.Technique + value },
            47 => total with { Wisdom = total.Wisdom + value },
            48 => total with { Luck = total.Luck + value },
            _ => throw new ArgumentOutOfRangeException(nameof(effect))
        };
    }

    /// <summary>
    /// The pet's Mark Savvy from its active learned skills, resolved against
    /// the pinned learned-skill content at the pet's current rank.
    /// </summary>
    public static PetSavvy Resolve(
        IPetLearnedSkillContentCatalog content,
        IEnumerable<(int FamilyType, int LearnedPriority)> activeSkills,
        decimal petRank)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(activeSkills);
        var total = PetSavvy.Zero;
        foreach (var (familyType, priority) in activeSkills)
        {
            if (familyType is < FirstFamilyType or > LastFamilyType ||
                !PetLearnedSkillResolver.TryResolveEffect(
                    content, familyType, priority, petRank, out var effect) ||
                !IsMarkEffect(effect.Effect))
            {
                continue;
            }
            total = Add(total, effect.Effect, effect.AbsoluteValue);
        }
        return total;
    }
}
