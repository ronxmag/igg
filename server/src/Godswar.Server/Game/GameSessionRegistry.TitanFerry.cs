using System.Collections.Concurrent;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Networking;

namespace Godswar.Server.Game;

/// <summary>
/// TITAN-FERRY: the furthest isle a Titans run's party has reached on foot (portal pads only, so a GM /tp does not
/// count) and the Ferryman's destination rule. The value only ever rises and is dropped with the run.
/// </summary>
internal sealed partial class GameSessionRegistry
{
    private readonly ConcurrentDictionary<WorldInstanceId, int> _titanFurthestIsle = new();

    internal ITitanFerryStore? TitanFerry { get; private set; }
    internal void ConfigureTitanFerry(ITitanFerryStore? store) => TitanFerry = store;

    /// <summary>A member walked a pad onto <paramref name="isle"/>: the run's furthest isle is at least that.</summary>
    internal void RecordTitanIslesReach(ClientSession session, int isle)
    {
        if (isle is < 1 or > TitanIslesPolicy.BossIsle ||
            !TryGetSessionWorldInstanceId(session, out var instanceId) || !IsLiveTitanIslesRun(instanceId))
        {
            return;
        }
        var furthest = _titanFurthestIsle.AddOrUpdate(instanceId, isle, (_, current) => Math.Max(current, isle));
        Console.WriteLine($"[titans] furthest isle instance={instanceId} furthest={furthest} (pad into {isle})");
        if (!IsLiveTitanIslesRun(instanceId))
        {
            // The run ended while this was recorded (ForgetTitanIslesRun may already have run): drop the entry.
            _titanFurthestIsle.TryRemove(instanceId, out _);
        }
    }

    /// <summary>A Titans run that is admitted, not terminated, not completed and inside its time limit.</summary>
    private bool IsLiveTitanIslesRun(WorldInstanceId instanceId)
    {
        TrainingGroundAdmission? admission;
        lock (_gate)
        {
            if (!_trainingAdmissions.TryGetValue(instanceId, out admission) ||
                !TitanIslesPolicy.TryGetByGroundKey(admission.Ground.Key, out _) ||
                _trainingTerminations.ContainsKey(instanceId))
            {
                return false;
            }
        }
        // Outside _gate: the progress lock is taken here, never inside it.
        return !TryGetTrainingGroundCompletion(instanceId, out _) && DateTimeOffset.UtcNow < admission.Deadline;
    }

    /// <summary>
    /// The run this session is in (a live Titans run) and where the Ferryman would take it: the furthest isle the
    /// party reached, capped at Isle 8 until the three lords are dead. <paramref name="targetIsle"/> is 1 when the
    /// party has not gone beyond the first isle (nothing to sell).
    /// </summary>
    internal bool TryResolveTitanFerry(ClientSession session, out WorldInstanceId instanceId, out int targetIsle)
    {
        targetIsle = 1;
        if (!TryGetSessionWorldInstanceId(session, out instanceId) || !IsLiveTitanIslesRun(instanceId))
        {
            return false;
        }
        var furthest = _titanFurthestIsle.TryGetValue(instanceId, out var reached) ? reached : 1;
        targetIsle = TitanFerryPolicy.TargetIsle(furthest, IsTitanIslesSealBroken(session));
        return true;
    }

    /// <summary>Whether the session is still in that live run (checked again after the debit, before the move).</summary>
    internal bool IsTitanFerryRunCurrent(ClientSession session, WorldInstanceId instanceId) =>
        TryGetSessionWorldInstanceId(session, out var current) && current == instanceId && IsLiveTitanIslesRun(instanceId);
}
