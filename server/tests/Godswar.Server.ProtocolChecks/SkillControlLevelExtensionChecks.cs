using Godswar.Server.Game;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// SKILL-CONTROLS-L6-10 (8 Dec 2026): Stun, Expose Armor, Freeze, Silence,
/// Shackle and the Spear/Meteor Blast Internal Injury rider at levels 6-10
/// (B22 K1 ids x5..x9, released in W12) resolve through their level-5 entry:
/// same status, duration, cooldown, odds and target shape; MP equal to the
/// published K1 row; priority +1 per level; Expose Armor and Internal Injury
/// magnitudes x1.12 per level; Shackle's 75 percent reduction unchanged.
/// See server/docs/skill-controls-l6-10-20261208.md.
/// </summary>
internal static class SkillControlLevelExtensionChecks
{
    public const string CheckName =
        "Skill controls levels 6-10 apply the level-5 status (Stun, Freeze, Silence, Shackle, Expose Armor, Internal Injury)";

    // MP of the published B22 K1 rows
    // (Development/batch-2026-11-22/K1/sql/01-skill-levels-apply.sql).
    private static readonly Dictionary<int, int> K1Mp = new()
    {
        [75] = 270, [76] = 292, [77] = 315, [78] = 340, [79] = 367,
        [85] = 216, [86] = 233, [87] = 252, [88] = 272, [89] = 294,
        [325] = 454, [326] = 490, [327] = 529, [328] = 571, [329] = 617,
        [335] = 972, [336] = 1_050, [337] = 1_134, [338] = 1_224, [339] = 1_322,
        [355] = 270, [356] = 292, [357] = 315, [358] = 340, [359] = 367,
        [605] = 529, [606] = 572, [607] = 617, [608] = 667, [609] = 720,
        [795] = 508, [796] = 548, [797] = 592, [798] = 639, [799] = 691
    };

    private static readonly int[] LevelFiveIds = [74, 84, 324, 334, 354, 604, 794];

    internal static int K1Mana(int skillId) =>
        K1Mp.TryGetValue(skillId, out var mana)
            ? mana
            : throw new ArgumentOutOfRangeException(nameof(skillId));

    public static async Task RunAsync()
    {
        CheckHostileStatusCatalogue();
        CheckMonsterStunCatalogue();
        CheckPvpControlAdmission();
        await TrainingDummySkillChecks.CheckControlLevelsSixToTenRuntimeAsync();
    }

    private static void CheckHostileStatusCatalogue()
    {
        foreach (var levelFive in LevelFiveIds)
        {
            Check.True(
                TrainingDummyHostileStatusSkillCatalog.TryGet(
                    levelFive,
                    out var basis),
                $"level-5 hostile status skill {levelFive} is present");
            for (var steps = 1; steps <= 5; steps++)
            {
                var skillId = levelFive + steps;
                Check.True(
                    TrainingDummyHostileStatusSkillCatalog.TryGet(
                        skillId,
                        out var actual),
                    $"hostile status skill {skillId} (level {5 + steps}) resolves");
                actual.Validate();
                Check.True(
                    actual.SkillId == skillId &&
                    actual.RequiredProfession == basis.RequiredProfession &&
                    actual.StatusId == basis.StatusId &&
                    actual.NativeStatusOddsRating ==
                        basis.NativeStatusOddsRating &&
                    actual.Kind == basis.Kind &&
                    actual.Priority == basis.Priority + steps &&
                    actual.Duration == basis.Duration &&
                    actual.Cooldown == basis.Cooldown &&
                    actual.TargetMode == basis.TargetMode &&
                    actual.Range == basis.Range &&
                    actual.Trigger == basis.Trigger &&
                    actual.Control == basis.Control &&
                    actual.ManaCost == K1Mana(skillId),
                    $"skill {skillId} keeps the level-5 status {basis.StatusId}, duration, cooldown and shape, " +
                    $"priority +{steps} and the published MP {K1Mana(skillId)} (got {actual.ManaCost})");
                Check.True(
                    actual.PhysicalDefenseModifier ==
                        SkillLevelExtension.Scale(
                            basis.PhysicalDefenseModifier,
                            steps) &&
                    actual.MagicDefenseModifier ==
                        SkillLevelExtension.Scale(
                            basis.MagicDefenseModifier,
                            steps) &&
                    actual.PhysicalDamageTakenIncreaseBasisPoints ==
                        SkillLevelExtension.Scale(
                            basis.PhysicalDamageTakenIncreaseBasisPoints,
                            steps) &&
                    actual.PhysicalDamageReductionBasisPoints ==
                        basis.PhysicalDamageReductionBasisPoints &&
                    actual.MagicDamageReductionBasisPoints ==
                        basis.MagicDamageReductionBasisPoints,
                    $"skill {skillId} scales magnitudes x1.12 per level and keeps Shackle's reduction");
            }
        }

        var found =
            TrainingDummyHostileStatusSkillCatalog.TryGet(89, out var expose10) &
            TrainingDummyHostileStatusSkillCatalog.TryGet(329, out var spear10) &
            TrainingDummyHostileStatusSkillCatalog.TryGet(339, out var meteor10) &
            TrainingDummyHostileStatusSkillCatalog.TryGet(799, out var shackle10);
        Check.True(
            found &&
            expose10.PhysicalDefenseModifier == -705 &&
            expose10.MagicDefenseModifier == -529 &&
            spear10.PhysicalDamageTakenIncreaseBasisPoints == 2_644 &&
            meteor10.PhysicalDamageTakenIncreaseBasisPoints == 2_644 &&
            shackle10.PhysicalDamageReductionBasisPoints == 7_500 &&
            shackle10.MagicDamageReductionBasisPoints == 7_500,
            $"level 10 values: Expose Armor -400/-300 -> {expose10.PhysicalDefenseModifier}/{expose10.MagicDefenseModifier}, " +
            $"Internal Injury 1500 -> {spear10.PhysicalDamageTakenIncreaseBasisPoints} bp, Shackle stays 7500 bp");

        Check.True(
            !TrainingDummyHostileStatusSkillCatalog.TryGet(69, out _) &&
            !TrainingDummyHostileStatusSkillCatalog.TryGet(319, out _) &&
            !TrainingDummyHostileStatusSkillCatalog.TryGet(345, out _) &&
            !TrainingDummyHostileStatusSkillCatalog.TryGet(95, out _) &&
            !TrainingDummyHostileStatusSkillCatalog.TryGet(1_075, out _),
            "levels 6-10 are added only for families that have a level-5 hostile status");
    }

    private static void CheckMonsterStunCatalogue()
    {
        Check.True(
            MonsterStunSkillCatalog.TryGet(74, out var basis),
            "monster Stun 5 is present");
        for (var steps = 1; steps <= 5; steps++)
        {
            var skillId = 74 + steps;
            Check.True(
                MonsterStunSkillCatalog.TryGet(skillId, out var actual) &&
                actual.SkillId == skillId &&
                actual.StatusId == MonsterStunSkillCatalog.StunnedStatusId &&
                actual.Duration == MonsterStunSkillCatalog.StunDuration &&
                actual.Cooldown == basis.Cooldown &&
                actual.StatusOdds == basis.StatusOdds &&
                actual.Priority == basis.Priority + steps,
                $"monster Stun {skillId} (level {5 + steps}) stuns like level 5");
        }

        Check.True(
            !MonsterStunSkillCatalog.TryGet(80, out _) &&
            !MonsterStunSkillCatalog.TryGet(85, out _),
            "monster Stun does not leak into the next family");
    }

    // The PvP control cast (GameClientHandler.PvpSkillCasting.cs
    // TryHandlePvpControlCastAsync) admits a catalogue entry when it is a
    // single-target control of the caster's profession; it then spends
    // control.ManaCost and lands at combat.skill_dot_chance.
    private static void CheckPvpControlAdmission()
    {
        foreach (var levelFive in new[] { 74, 354, 604, 794 })
        {
            foreach (var skillId in new[] { levelFive, levelFive + 5 })
            {
                Check.True(
                    TrainingDummyHostileStatusSkillCatalog.TryGet(
                        skillId,
                        out var control) &&
                    control.TargetMode ==
                        HostileStatusTargetMode.SingleTarget &&
                    control.Trigger ==
                        HostileStatusApplicationTrigger.CommittedCast &&
                    control.Control != HostileStatusControlFlags.None &&
                    MonsterControlSkillPolicy.TryGet(skillId, out _),
                    $"PvP control {skillId} passes the control-cast gate");
            }
        }
    }
}
