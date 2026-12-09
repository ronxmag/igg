using Godswar.Server.Game;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// SKILL-CONTROLS-L6-10 (8 Dec 2026): levels 6-10 of the status-only controls
// must commit the same status as level 5 through the authoritative hostile
// status transaction (the path PvP control casts and the training dummy share
// for admission). The skill row is the published B22 K1 row: the level-5 row
// with its own id and the K1 MP.
internal static partial class TrainingDummySkillChecks
{
    internal static async Task CheckControlLevelsSixToTenRuntimeAsync()
    {
        var cases = new (int LevelFive, int Profession, uint StatusId)[]
        {
            (74, 0, 331),
            (84, 0, 104),
            (354, 1, 305),
            (604, 3, 364),
            (794, 2, 408)
        };
        var id = 8_700;
        foreach (var (levelFive, profession, statusId) in cases)
        {
            foreach (var skillId in new[] { levelFive, levelFive + 5 })
            {
                id++;
                Check.True(
                    TrainingDummyHostileStatusSkillCatalog.TryGet(
                        skillId,
                        out var definition),
                    $"hostile status skill {skillId} resolves (level {skillId % 10 + 1})");
                Check.True(
                    GameplayContentTestFixtures.Runtime.SkillCombat.TryGet(
                        levelFive,
                        out var levelFiveRow),
                    $"level-5 skill row {levelFive} is published");
                var skill = skillId == levelFive
                    ? levelFiveRow
                    : levelFiveRow with
                    {
                        SkillId = skillId,
                        Mp = SkillControlLevelExtensionChecks.K1Mana(skillId)
                    };
                var attacker = Player(
                    id,
                    id,
                    "CtlLevel" + skillId,
                    map: 0,
                    camp: 0,
                    profession: (byte)profession);
                await using var fixture = await Fixture.CreateAsync(
                    attacker: attacker);
                var revision = FindStatusOnlyRevision(
                    fixture,
                    definition,
                    applied: true);
                var initialMana = fixture.Attacker.CurrentMp;
                var decision = await fixture.Registry
                    .ResolveTrainingDummyHostileStatusCastAsync(
                        fixture.AttackerSocket.Session,
                        LocalPlayerObjectId,
                        fixture.TargetObjectId,
                        skill,
                        definition,
                        () => revision,
                        DateTimeOffset.UtcNow,
                        CancellationToken.None);
                Check.True(
                    decision.Accepted &&
                    decision.Targets.Count == 1 &&
                    decision.Targets[0].Application.Applied &&
                    decision.Targets[0].Application.ActiveStatus is { } active &&
                    active.Definition.StatusId == statusId &&
                    fixture.Attacker.CurrentMp ==
                        initialMana - skill.Mp,
                    $"skill {skillId} commits status {statusId} and spends its published {skill.Mp} MP " +
                    $"(accepted={decision.Accepted} reason={decision.RejectionReason} targets={decision.Targets.Count})");
            }
        }
    }
}
