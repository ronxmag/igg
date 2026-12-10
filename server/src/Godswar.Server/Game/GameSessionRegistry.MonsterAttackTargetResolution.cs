using Godswar.Server.Game.WorldInstances;

namespace Godswar.Server.Game;

internal sealed partial class GameSessionRegistry
{
    private IReadOnlyList<GameSessionContext>
        SnapshotMonsterAttackMembers(
            WorldInstanceRuntime runtime) =>
        InvokeWorldOwner(
            runtime,
            static map => map.Snapshot());

    private GameSessionContext? ResolveCurrentMonsterAttackTarget(
        WorldInstanceRuntime runtime,
        IReadOnlyList<GameSessionContext> members,
        int targetCharacterId,
        MonsterRuntimeUpdate attack,
        DateTimeOffset controlAt)
    {
        // ROUND2: a GM in god mode (/god on) is never a valid target, so the
        // hit is dropped exactly like a hit on a player who already left.
        if (Application.Operators.OperatorControls.IsInvulnerable(targetCharacterId))
        {
            return null;
        }

        var candidate = members.FirstOrDefault(context =>
            context.WorldReady &&
            context.CharacterId == targetCharacterId);
        if (candidate is null ||
            !_sessions.TryGetValue(
                candidate.Session,
                out var current) ||
            current.WorldInstanceId != runtime.InstanceId ||
            current.CharacterId != targetCharacterId ||
            !current.WorldReady ||
            attack.TargetObjectId is { } emittedObjectId &&
            current.ObjectId != emittedObjectId ||
            attack.TargetOwnership is { } emittedOwnership &&
            current.Ownership != emittedOwnership ||
            attack.TargetWorldInstanceId is { } emittedWorldInstanceId &&
            current.WorldInstanceId != emittedWorldInstanceId ||
            attack.TargetWorldRevision is { } emittedWorldRevision &&
            current.WorldRevision != emittedWorldRevision ||
            attack.TargetWorldMembershipEpoch is { } emittedEpoch &&
            current.WorldMembershipEpoch != emittedEpoch ||
            attack.TargetLifeRevision is { } emittedLifeRevision &&
            (!_playerLifeRevisions.TryGetValue(
                 current.Session,
                 out var currentLifeRevision) ||
             currentLifeRevision != emittedLifeRevision))
        {
            return null;
        }

        // MONSTER-CONTROLS (8 Dec 2026): a control that landed after this
        // attack was emitted cancels it (interruption revision), and an
        // active Stun/Shackle blocks it. The guard existed but had no caller.
        if (!IsMonsterBasicAttackControlAllowedLocked(runtime, attack, controlAt))
        {
            return null;
        }

        return current;
    }

    private static bool HasExactEmittedMonsterTarget(
        MonsterRuntimeUpdate attack) =>
        attack.TargetObjectId is > 0 &&
        attack.TargetLifeRevision is >= 0 &&
        attack.TargetOwnership is { IsValid: true } &&
        attack.TargetWorldInstanceId is { IsValid: true } &&
        attack.TargetWorldRevision is >= 0 &&
        attack.TargetWorldMembershipEpoch is > 0;

    private void ClearMonsterAttackAggro(
        WorldInstanceRuntime runtime,
        int targetCharacterId,
        DateTimeOffset now) =>
        InvokeWorldOwner(
            runtime,
            map => map.ClearMonsterAggroForCharacter(
                targetCharacterId,
                now));
}
