using System.Collections.Concurrent;
using Godswar.Server.Networking;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game.WorldInstances;

namespace Godswar.Server.Game;

// GM-TELEPORT: private runs a GM opened from the map list (/tp <instance map>). Every such run is remembered here so an
// empty one is retired (drain, close, remove) the next time any GM uses /tp, /maps or /leave, and so at most
// GmTeleportCatalog.MaximumGmRuns are alive at once. A run with a Training Ground admission (Heracles, the Warriors'
// grounds, the Isles of the Titans) is left to that run's own end and retirement.
internal sealed partial class GameSessionRegistry
{
    private static readonly TimeSpan GmRunGrace = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<WorldInstanceId, GmRunRecord> _gmRuns = new();

    internal sealed record GmRunRecord(int CharacterId, short MapId, bool Encounter, DateTimeOffset CreatedAt);

    private readonly object _gmRunSlotGate = new();
    private int _gmRunSlotsReserved;

    internal void RememberGmRun(WorldInstanceId instanceId, GmRunRecord record) => _gmRuns[instanceId] = record;

    /// <summary>
    /// Takes one of the GmTeleportCatalog.MaximumGmRuns slots before a run is created, so two GMs at once cannot
    /// overshoot the cap. Release it with <see cref="ReleaseGmRunSlot"/> once the run is remembered or abandoned.
    /// </summary>
    internal bool TryReserveGmRunSlot()
    {
        lock (_gmRunSlotGate)
        {
            foreach (var id in _gmRuns.Keys)
            {
                if (!WorldInstances.TryFind(id, out _))
                {
                    _gmRuns.TryRemove(id, out _);
                }
            }

            if (_gmRuns.Count + _gmRunSlotsReserved >= GmTeleportCatalog.MaximumGmRuns)
            {
                return false;
            }

            _gmRunSlotsReserved++;
            return true;
        }
    }

    internal void ReleaseGmRunSlot()
    {
        lock (_gmRunSlotGate)
        {
            _gmRunSlotsReserved = Math.Max(0, _gmRunSlotsReserved - 1);
        }
    }

    /// <summary>This GM session as a one-member roster (the shape every exact-instance starter takes).</summary>
    internal LegacyInstancePartyMember? DescribeGmRunMember(ClientSession session)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session, out var context) || context.Session.IsDisconnected)
            {
                return null;
            }

            return new LegacyInstancePartyMember(
                context.Session,
                context.AccountId,
                context.CharacterId,
                context.CharacterName,
                context.Character.Level,
                context.Character.Profession,
                context.RealmId,
                context.WorldInstanceId,
                context.MapId,
                context.Ownership);
        }
    }

    /// <summary>Retires every GM-opened run that has stood empty past the grace period. Returns how many went.</summary>
    internal async Task<int> RetireEmptyGmRunsAsync(CancellationToken cancellationToken)
    {
        var retired = 0;
        var now = DateTimeOffset.UtcNow;
        foreach (var (instanceId, record) in _gmRuns.ToArray())
        {
            if (!WorldInstances.TryFind(instanceId, out var runtime))
            {
                _gmRuns.TryRemove(instanceId, out _);
                continue;
            }

            if (now - record.CreatedAt < GmRunGrace || IsTrainingGroundAdmission(instanceId))
            {
                continue;
            }

            try
            {
                if (await TryRetireEmptyGmRunAsync(runtime, cancellationToken))
                {
                    _gmRuns.TryRemove(instanceId, out _);
                    retired++;
                    Console.WriteLine($"[gm-tp] retired empty GM run instance={instanceId} map={record.MapId}");
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Console.Error.WriteLine($"[gm-tp] GM run retirement faulted instance={instanceId}: {error.Message}");
            }
        }

        return retired;
    }

    private async Task<bool> TryRetireEmptyGmRunAsync(WorldInstanceRuntime runtime, CancellationToken cancellationToken)
    {
        var instanceId = runtime.InstanceId;
        for (var phase = 0; phase < 3; phase++)
        {
            if (!WorldInstances.TryFind(instanceId, out var current))
            {
                return true;
            }

            var descriptor = current.Descriptor;
            if (descriptor.Kind != InstanceKind.Dungeon)
            {
                return false;
            }

            bool empty;
            if (descriptor.LifecycleState == WorldInstanceLifecycleState.Closed)
            {
                empty = current.Map.Population == 0;
            }
            else
            {
                if (current.Owner.GetSnapshot().State != SingleOwnerMailboxState.Accepting)
                {
                    return false;
                }

                empty = InvokeWorldOwner(current, static map => map.Population == 0, cancellationToken);
            }

            if (!empty)
            {
                return false;
            }

            var at = Maximum(DateTimeOffset.UtcNow, descriptor.LastTransitionAt);
            var result = descriptor.LifecycleState switch
            {
                WorldInstanceLifecycleState.Active =>
                    await WorldInstances.BeginDrainAsync(instanceId, descriptor.Revision, at, cancellationToken),
                WorldInstanceLifecycleState.Draining =>
                    await WorldInstances.CloseAsync(instanceId, descriptor.Revision, at, cancellationToken),
                WorldInstanceLifecycleState.Closed =>
                    await WorldInstances.RemoveClosedAsync(instanceId, cancellationToken),
                _ => default
            };
            if (result.Status is WorldInstanceRuntimeDirectoryStatus.Removed or
                WorldInstanceRuntimeDirectoryStatus.InstanceNotFound)
            {
                ForgetAtlantisRun(instanceId);
                ForgetHarborAttackRun(instanceId);
                return true;
            }

            if (result.Status is not (WorldInstanceRuntimeDirectoryStatus.Draining or
                WorldInstanceRuntimeDirectoryStatus.Closed))
            {
                return false;
            }
        }

        return false;
    }
}
