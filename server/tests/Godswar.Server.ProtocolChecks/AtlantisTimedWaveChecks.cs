using Godswar.Server.Application.Rates;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game.WorldInstances;

namespace Godswar.Server.ProtocolChecks;

// ATLANTIS-TIMED (the admin 2026-11-26): timed wave releases (all 25 out by 20 minutes at 50 s) and per-group placement.
internal static class AtlantisTimedWaveChecks
{
    public const string CheckName = "Atlantis timed waves: release schedule, any-wave kills, placement along the walk";
    private static readonly DateTimeOffset Start = new(2026, 11, 26, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(50);

    public static Task RunAsync()
    {
        CheckSchedule();
        CheckPlacement();
        CheckRate();
        return Task.CompletedTask;
    }

    private static AtlantisWaveRuntime Create(TimeSpan interval) => new(WorldInstanceDescriptor.Create(
        RealmId.Tempest, WorldInstanceId.New(), new(205), InstanceKind.Dungeon, 5, Start), Start, interval);

    private static AtlantisWaveMonsterIdentity[] Identities(AtlantisWavePublication wave) =>
        wave.Definition.Slots.Select(slot => new AtlantisWaveMonsterIdentity(
            checked((uint)(5_000 + wave.Token.WaveIndex * 12 + slot.SlotIndex)), 1, slot.Rank)).ToArray();

    private static void CheckSchedule()
    {
        var run = Create(Interval);
        var id = run.Snapshot().WorldInstanceId;
        var first = run.PreviewPendingWave(Start);
        Check.True(first is not null && first.Token.WaveIndex == 0 &&
            first.Definition.Slots[0].DisplayName == "Mudskipper",
            "the first Mudskipper group is due at the start");
        var bound = new List<AtlantisWaveMonsterIdentity[]>();
        var w0 = Identities(first!);
        Check.True(run.BindPendingWave(first!.Token, w0, Start).Outcome == AtlantisWaveBindOutcome.Bound,
            "the first group binds at the start");
        bound.Add(w0);
        Check.True(run.PreviewPendingWave(Start.AddSeconds(49)) is null,
            "the second group is not due before 50 s, killed or not");
        Check.True(run.RecordCommittedKill(id, w0[0].ObjectId, 1, Start.AddSeconds(49)).Outcome ==
            AtlantisWaveKillOutcome.Applied, "a kill in the first group is applied");
        var second = run.PreviewPendingWave(Start.AddSeconds(50));
        Check.True(second is not null && second.Token.WaveIndex == 1,
            "the second group is due at 50 s although the first is not cleared");
        Check.True(run.BindPendingWave(second!.Token with { WaveIndex = 2 }, Identities(second), Start.AddSeconds(50)).Outcome ==
            AtlantisWaveBindOutcome.WrongWave, "a later group cannot jump the queue");
        var w1 = Identities(second);
        Check.True(run.BindPendingWave(second.Token, w1, Start.AddSeconds(50)).Outcome == AtlantisWaveBindOutcome.Bound,
            "the second group binds at its time");
        bound.Add(w1);
        Check.True(run.TryGetActiveMonster(id, w0[1].ObjectId, 1, out _) && run.TryGetActiveMonster(id, w1[0].ObjectId, 1, out _),
            "monsters of both released groups are fightable");
        for (var wave = 2; wave < AtlantisWavePlan.WaveCount; wave++)
        {
            var at = Start + Interval * wave;
            Check.True(run.PreviewPendingWave(at - TimeSpan.FromSeconds(1)) is null, "no group comes early");
            var pending = run.PreviewPendingWave(at);
            Check.True(pending is not null && pending.Token.WaveIndex == wave, "each group comes at start + index x 50 s");
            var ids = Identities(pending!);
            Check.True(run.BindPendingWave(pending!.Token, ids, at).Outcome == AtlantisWaveBindOutcome.Bound,
                "each group binds at its time");
            bound.Add(ids);
        }
        Check.True(Interval * (AtlantisWavePlan.WaveCount - 1) == TimeSpan.FromMinutes(20) &&
            run.PreviewPendingWave(Start.AddMinutes(21)) is null && run.NextReleaseAt() is null,
            "all 25 groups are out by 20 minutes and nothing more comes");
        var end = Start.AddMinutes(25);
        var cleared = 0;
        AtlantisWaveKillOutcome last = default;
        foreach (var identity in bound.SelectMany(static ids => ids).Skip(1).Reverse())
        {
            last = run.RecordCommittedKill(id, identity.ObjectId, 1, end).Outcome;
            Check.True(last is AtlantisWaveKillOutcome.Applied or AtlantisWaveKillOutcome.WaveCleared or
                AtlantisWaveKillOutcome.RunCompleted, "kills in any released group are accepted, in any order");
            if (last == AtlantisWaveKillOutcome.WaveCleared) cleared++;
        }
        Check.True(last == AtlantisWaveKillOutcome.RunCompleted && cleared == AtlantisWavePlan.WaveCount - 1 &&
            run.Snapshot().CommittedKillCount == AtlantisWavePlan.TotalMonsterCount &&
            run.Snapshot().State == AtlantisWaveState.Completed,
            "the wave ledger completes when all 245 monsters of all 25 groups are dead");
        Check.True(run.RecordCommittedKill(id, w0[3].ObjectId, 1, end).Outcome == AtlantisWaveKillOutcome.RunNotActive,
            "a completed ledger refuses further kills");

        var late = Create(Interval);
        var lateFirst = late.PreviewPendingWave(Start)!;
        late.BindPendingWave(lateFirst.Token, Identities(lateFirst), Start);
        Check.True(late.PreviewPendingWave(Start + AtlantisEncounterPolicy.TimeLimit) is null &&
            late.Snapshot().State == AtlantisWaveState.TimedOut, "nothing is released at or after the deadline");

        var gated = Create(TimeSpan.Zero);
        var g0 = gated.PreviewPendingWave(Start)!;
        gated.BindPendingWave(g0.Token, Identities(g0), Start);
        Check.True(gated.PreviewPendingWave(Start.AddMinutes(5)) is null && gated.NextReleaseAt() is null,
            "interval 0 keeps the old clear-gated waves");
    }

    private static void CheckPlacement()
    {
        var points = new List<(float X, float Z, string What)>();
        for (var stage = 0; stage < AtlantisMonsterTemplatePolicy.StageCount; stage++)
        {
            for (var group = 0; group < AtlantisWavePlan.GroupsPerStage - 1; group++)
            {
                for (var slot = 0; slot < AtlantisMonsterTemplatePolicy.GroupMemberCount; slot++)
                {
                    var timed = AtlantisMonsterTemplatePolicy.ResolveTimedGroupMember(stage, group, slot);
                    var central = AtlantisMonsterTemplatePolicy.ResolveGroupMember(stage, slot);
                    Check.True(timed.TemplateKey == central.TemplateKey && timed.Rank == central.Rank && timed.Y == 0f,
                        "a timed group keeps the approved species and ranks");
                    points.Add((timed.X, timed.Z, $"s{stage}g{group}"));
                }
            }
            var boss = AtlantisMonsterTemplatePolicy.ResolveTimedBoss(stage);
            Check.True(boss.TemplateKey == AtlantisMonsterTemplatePolicy.ResolveBoss(stage).TemplateKey &&
                boss.Rank == AtlantisMonsterRank.Boss, "a timed boss keeps the approved boss");
            points.Add((boss.X, boss.Z, $"s{stage}boss"));
        }
        Check.Equal(AtlantisWavePlan.TotalMonsterCount, points.Count, "every one of the 245 monsters has a timed spot");
        var crowded = 0;
        for (var a = 0; a < points.Count; a++)
        {
            for (var b = a + 1; b < points.Count; b++)
            {
                var dx = points[a].X - points[b].X;
                var dz = points[a].Z - points[b].Z;
                if (dx * dx + dz * dz < 16f) crowded++;
            }
        }
        Check.Equal(0, crowded, "all 245 timed spots are at least four units apart (several groups are alive at once)");
        var firstGroup = Enumerable.Range(0, 12).Select(slot =>
            AtlantisMonsterTemplatePolicy.ResolveTimedGroupMember(0, 0, slot)).ToArray();
        var nearest = firstGroup.Min(member => MathF.Sqrt(MathF.Pow(member.X - 171f, 2) + MathF.Pow(member.Z - 24f, 2)));
        Check.True(firstGroup[0].TemplateKey == "B_normalG_fish_001" && nearest is >= 5f and <= 15f,
            "the first Mudskippers stand a few steps from the arrival (171,24)");
        var finalBoss = AtlantisMonsterTemplatePolicy.ResolveTimedBoss(4);
        Check.True(finalBoss.X == -74f && finalBoss.Z == 31f, "the last boss keeps the central room");
        Check.Throws<ArgumentOutOfRangeException>(() =>
            AtlantisMonsterTemplatePolicy.ResolveTimedGroupMember(0, 4, 0), "group 4 is the boss, not a timed group");
    }

    private static void CheckRate()
    {
        var definition = ServerRateCatalog.Definitions.Single(d => d.Key == ServerRateKeys.AtlantisWaveIntervalSeconds);
        Check.True(definition.DefaultValue == 50m && definition.MinimumValue == 0m && definition.MaximumValue == 96m,
            "instance.atlantis_wave_interval_seconds: default 50 (all out by 20 min), 0 = old clear-gated waves");
    }
}
