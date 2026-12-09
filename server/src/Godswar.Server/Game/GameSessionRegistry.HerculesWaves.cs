using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game.WorldInstances;
using Godswar.Server.Networking;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

// HERCULES-WAVES (the admin 2026-11-26, W52 rework 2026-11-27): Trials of Hercules bonus waves FOLLOW THE CLEAR. The first
// wave arrives a delay (rate instance.hercules_wave_delay_seconds, 120) after the original monsters are all dead, the
// next the same delay after the previous wave is all dead, instance.hercules_wave_count (2) waves in all (hot rates,
// pinned per run at admission). The reward is decided and written at the clear (GameSessionRegistry.TrainingGround.cs);
// the run then stays open only for the waves: its end panel and the trip home wait.
internal sealed partial class GameSessionRegistry
{
    /// <summary>A refused release is retried each tick; after this long past its due time the run stops waiting for it.</summary>
    private static readonly TimeSpan HerculesWaveGiveUpAfter = TimeSpan.FromSeconds(30);

    /// <summary>The waves a new Heracles run gets (none for the Warriors' grounds).</summary>
    private static HerculesWavePlan PlanHerculesWaves(TrainingGroundDefinition ground) =>
        ground.MapId == HerculesTrialPolicy.MapId
            ? HerculesTrialPolicy.Plan(Godswar.Server.Application.Rates.ServerRates.Current)
            : HerculesWavePlan.None;

    /// <summary>
    /// The planned waves whose every source monster is in this instance's loaded layout (only these are released).
    /// Waves are a BONUS: they never raise the one-clear target (156 today) and never change the clear or its reward.
    /// </summary>
    private static IReadOnlyList<HerculesWaveDefinition> ValidHerculesWaves(
        TrainingGroundAdmission admission,
        TrainingGroundClearPlan plan) =>
        admission.HerculesWaves.Waves
            .Where(wave => wave.SourceObjectIds.All(plan.LayoutTemplates.ContainsKey))
            .ToArray();

    /// <summary>W52: whether the run is cleared and held open for its bonus waves (revive and reconnect still work).</summary>
    private bool IsTrainingGroundHeldForWaves(WorldInstanceId instanceId) =>
        _trainingAdmissions.TryGetValue(instanceId, out var admission) &&
        admission.HerculesHoldEndedAt is null &&
        (Volatile.Read(ref admission.HerculesHeld) != 0 ||
         // the clear is only seen by the next tick: until then a Heracles run with waves planned is already held
         (admission.Ground.MapId == HerculesTrialPolicy.MapId && admission.HerculesWaves.Waves.Count > 0));

    /// <summary>
    /// W52 (lead 27 Nov): the reward is already written at the clear, so nobody is trapped while the bonus waves run. The Main
    /// City Transporter sends a member of a held (cleared, waves pending) run to his capital at once; he misses the waves.
    /// Same transfer as the end-panel leave; the run itself carries on for whoever stays (the 30-minute limit still ends it).
    /// </summary>
    internal bool TryResolveHerculesHeldLeave(ClientSession session, out AuthoritativeInstanceTransitionCommand command)
    {
        command = default;
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session, out var actor) ||
                !actor.WorldReady || actor.Session.IsDisconnected ||
                actor.Character.CurrentMap != actor.MapId ||
                actor.MapId != HerculesTrialPolicy.MapId ||
                !actor.Ownership.IsValid ||
                !IsCurrentAccountSession(actor.AccountId, actor.Session, actor.Ownership) ||
                !_trainingAdmissions.TryGetValue(actor.WorldInstanceId, out var admission) ||
                !TryGetTrainingGroundCompletion(actor.WorldInstanceId, out _) ||
                !IsTrainingGroundHeldForWaves(actor.WorldInstanceId) ||
                DateTimeOffset.UtcNow >= admission.Deadline)
            {
                return false;
            }

            var ending = new InstanceRunEnding(actor.WorldInstanceId, InstanceRunKind.TrainingGround, "TrainingGround",
                actor.MapId, checked((ushort)admission.Ground.ClientSceneId), admission.DailyLimit, 0,
                DateTimeOffset.UtcNow, TimeSpan.Zero, null);
            command = BuildInstanceRunHomeCommand(ToInstanceRunEndMember(actor), ending);
            return true;
        }
    }

    /// <summary>
    /// W52: runs on every tick of a CLEARED Heracles run. Returns true while the run is still held for waves (the
    /// caller then skips the end panel), false when the end flow should start. The hold ends when: there are no waves
    /// (rate 0, or the layout lacks a source), every wave is released and dead, the next wave could not arrive before
    /// the time limit, the leader ended the run, nobody is left inside, or a due wave could not be released for 30 s.
    /// </summary>
    private async Task<bool> AdvanceHerculesPostClearAsync(
        WorldInstanceRuntime runtime,
        TrainingGroundAdmission admission,
        IReadOnlyList<GameSessionContext> members,
        DateTimeOffset completedAt,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (admission.HerculesHoldEndedAt is not null)
        {
            return false;
        }
        if (admission.Ground.MapId != HerculesTrialPolicy.MapId)
        {
            return false; // the Warriors' grounds and the Titan Isles end at the clear, as always
        }
        if (!_trainingClearPlans.TryGetValue(admission.InstanceId, out var plan))
        {
            return EndHerculesHold(admission, now, "layout not loaded");
        }

        var valid = ValidHerculesWaves(admission, plan);
        if (valid.Count == 0)
        {
            return EndHerculesHold(admission, now, "no waves planned");
        }
        if (members.Count == 0 || _trainingTerminations.ContainsKey(admission.InstanceId) || now >= admission.Deadline)
        {
            return EndHerculesHold(admission, now,
                members.Count == 0 ? "nobody inside" : now >= admission.Deadline ? "time limit" : "leader ended the run");
        }

        if (Volatile.Read(ref admission.HerculesHeld) == 0)
        {
            Volatile.Write(ref admission.HerculesHeld, 1);
            admission.NextHerculesWaveDueAt = completedAt + admission.HerculesWaves.Delay;
            Console.WriteLine(
                $"[hercules] cleared instance={admission.InstanceId} waves={valid.Count} " +
                $"first-due={(admission.NextHerculesWaveDueAt.Value - admission.StartedAt).TotalSeconds:F0}s into the run");
        }

        // A released wave must be all dead before the next one is timed (asked of the map, not counted from kills,
        // so a death with no reward settlement can never stall the run).
        if (admission.LastReleasedHerculesWave is { } lastNumber)
        {
            var alive = InvokeWorldOwner(runtime, map => map.HerculesWaveAliveCount(lastNumber));
            if (alive > 0)
            {
                return true;
            }
            admission.LastReleasedHerculesWave = null;
            if (admission.ReleasedHerculesWaves.Count >= valid.Count)
            {
                return EndHerculesHold(admission, now, "last wave beaten");
            }
            admission.NextHerculesWaveDueAt = now + admission.HerculesWaves.Delay;
            if (admission.NextHerculesWaveDueAt.Value < admission.Deadline)
            {
                await SendHerculesNoteAsync(members,
                    HerculesTrialPolicy.NextWaveNote(admission.ReleasedHerculesWaves.Count + 1, valid.Count,
                        (int)admission.HerculesWaves.Delay.TotalSeconds, cleared: false), cancellationToken);
            }
        }

        var next = valid[admission.ReleasedHerculesWaves.Count];
        var due = admission.NextHerculesWaveDueAt ?? now;
        if (due >= admission.Deadline)
        {
            return EndHerculesHold(admission, now, $"wave {next.Number} would arrive after the time limit");
        }
        if (!admission.HerculesFirstNoteSent)
        {
            admission.HerculesFirstNoteSent = true;
            await SendHerculesNoteAsync(members,
                HerculesTrialPolicy.NextWaveNote(1, valid.Count, (int)admission.HerculesWaves.Delay.TotalSeconds, cleared: true),
                cancellationToken);
        }
        if (now < due)
        {
            return true;
        }
        if (now >= due + HerculesWaveGiveUpAfter)
        {
            Console.Error.WriteLine($"[hercules] ERROR wave {next.Number} could not be released instance={admission.InstanceId}");
            return EndHerculesHold(admission, now, $"wave {next.Number} could not be released");
        }

        var lifetime = admission.Deadline - now;
        var outcome = InvokeWorldOwner(runtime, map =>
        {
            var ok = map.TryReleaseHerculesWave(next, lifetime, now, out var released, out var reason);
            return (Ok: ok, Count: released.Count, Reason: reason);
        });
        if (!outcome.Ok)
        {
            LogTrainingGroundDeferred(admission.InstanceId, now,
                new InvalidOperationException($"hercules wave {next.Number}: {outcome.Reason}"));
            return true;
        }

        admission.ReleasedHerculesWaves.Add(next.Number);
        admission.LastReleasedHerculesWave = next.Number;
        admission.NextHerculesWaveDueAt = null;
        Console.WriteLine(
            $"[hercules] wave {next.Number} released instance={admission.InstanceId} " +
            $"after-clear={(now - completedAt).TotalSeconds:F0}s monsters={outcome.Count} target={RunGround(admission).TargetScore}");
        if (outcome.Count > 0)
        {
            await SendHerculesNoteAsync(members,
                HerculesTrialPolicy.WaveNote(admission.ReleasedHerculesWaves.Count, valid.Count, outcome.Count),
                cancellationToken);
        }
        return true;
    }

    private bool EndHerculesHold(TrainingGroundAdmission admission, DateTimeOffset now, string why)
    {
        admission.HerculesHoldEndedAt = now;
        Volatile.Write(ref admission.HerculesHeld, 0);
        Console.WriteLine($"[hercules] hold ended instance={admission.InstanceId}: {why}");
        return false;
    }

    private async Task SendHerculesNoteAsync(
        IReadOnlyList<GameSessionContext> members,
        string note,
        CancellationToken cancellationToken)
    {
        Console.WriteLine($"[hercules] note to {members.Count} member(s): {note}");
        foreach (var member in members)
        {
            if (!member.WorldReady || member.Session.IsDisconnected)
            {
                continue;
            }
            try
            {
                // Real-client rig check: 10169 (ServerNote) is a modal OK box mid-fight; the wave line goes to the
                // client's own lower-right personal log instead (no pop-up).
                await member.Session.SendAsync(PacketBuilder.PersonalNotice(System.Text.Encoding.ASCII.GetBytes(note)),
                    cancellationToken, "HerculesWaveNote");
            }
            catch (Exception error) when (error is not OperationCanceledException ||
                !cancellationToken.IsCancellationRequested)
            {
                Console.Error.WriteLine($"[hercules] wave note failed character={member.CharacterId}: {error.Message}");
            }
        }
    }
}
