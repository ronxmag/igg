using System.Collections.Concurrent;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Networking;
using Godswar.Server.State;
using Godswar.Server.World.Systems.Combat;

namespace Godswar.Server.Game;

/// <summary>
/// PVP-FACTION (K, G2, the admin 8 Dec 2026: "should never be able to hurt own faction unless in duel arena battle
/// zone which is the ring area"): a stun, freeze, silence or shackle put on through a Duel Arena ring grant
/// (<see cref="PvpEntitlementKind.MutualDuel"/>, which is how the same faction can be hit at all) ends as soon as
/// either player is no longer in the ring: the waiting area (teleport or revive), another map, logged out, or the
/// ring switched off (<c>pvp.duel_arena</c>). Before, it ran its full time after the ring. Ring DoTs stop on their
/// own (each tick is admitted again, ElementalCombat.PeriodicPlayers.cs). Checked by polling in the player
/// recovery pump, so no movement, teleport or revive path needs its own hook.
/// </summary>
internal sealed partial class GameSessionRegistry
{
    internal readonly record struct DuelArenaControl(
        int TargetCharacterId,
        long SourceCharacterId,
        uint StatusId,
        DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<(ClientSession Target, int Kind), DuelArenaControl>
        _duelArenaControls = new();

    internal int TrackedDuelArenaControlCount => _duelArenaControls.Count;

    /// <summary>
    /// Remembers a control status that a ring grant allowed. <paramref name="appliedAt"/> must be the time
    /// given to <see cref="ApplyRuntimeStatusAndPublishAsync"/>, so the status can be matched exactly later.
    /// </summary>
    internal void TrackDuelArenaControl(
        ClientSession target,
        PvpEligibilityResult admission,
        long sourceCharacterId,
        SkillStatusEffectDefinition definition,
        DateTimeOffset appliedAt)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!admission.Allowed ||
            admission.EntitlementKind != PvpEntitlementKind.MutualDuel ||
            definition.Beneficial ||
            !_sessions.TryGetValue(target, out var context))
        {
            return;
        }

        _duelArenaControls[(target, definition.Kind)] = new DuelArenaControl(
            context.CharacterId,
            sourceCharacterId,
            definition.StatusId,
            appliedAt + definition.Duration);
    }

    internal async Task<int> EndDuelArenaControlsOutsideRingAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (_duelArenaControls.IsEmpty)
        {
            return 0;
        }

        var ended = 0;
        foreach (var (key, control) in _duelArenaControls.ToArray())
        {
            if (control.ExpiresAt <= now)
            {
                _duelArenaControls.TryRemove(new(key, control));
                continue;
            }

            string? reason;
            lock (_gate)
            {
                reason = DuelArenaControlEndReasonLocked(key.Target, control);
            }

            if (reason is null ||
                !_duelArenaControls.TryRemove(new(key, control)))
            {
                continue;
            }

            var removed = await RemoveRuntimeStatusIfCurrentAsync(
                key.Target,
                key.Kind,
                control.StatusId,
                control.ExpiresAt,
                now,
                "pvp-ring-control-ended",
                cancellationToken);
            Console.WriteLine(
                $"[pvp-faction] ring control ended target={control.TargetCharacterId} source={control.SourceCharacterId} " +
                $"status={control.StatusId} reason={reason} removed={removed}");
            ended++;
        }

        return ended;
    }

    private string? DuelArenaControlEndReasonLocked(
        ClientSession targetSession,
        DuelArenaControl control)
    {
        if (!_sessions.TryGetValue(targetSession, out var target) ||
            target.CharacterId != control.TargetCharacterId)
        {
            return "target-gone";
        }

        if (!ArenaFeatureGates.DuelArenaPvp)
        {
            return "ring-off";
        }

        if (!DuelArenaCombatArea.Contains(
                target.Character.CurrentMap,
                target.Character.PositionX,
                target.Character.PositionZ))
        {
            return "target-left-ring";
        }

        var source = _sessions.Values.FirstOrDefault(candidate =>
            candidate.WorldReady &&
            candidate.CharacterId == control.SourceCharacterId);
        if (source is null)
        {
            return "source-gone";
        }

        return DuelArenaCombatArea.Contains(
                source.Character.CurrentMap,
                source.Character.PositionX,
                source.Character.PositionZ)
            ? null
            : "source-left-ring";
    }

    /// <summary>
    /// Removes one runtime status when it is still exactly the application that was recorded (same id and
    /// deadline; a newer application of the same kind is left alone), then publishes the change like an expiry.
    /// </summary>
    private async Task<bool> RemoveRuntimeStatusIfCurrentAsync(
        ClientSession session,
        int kind,
        uint statusId,
        DateTimeOffset expiresAt,
        DateTimeOffset now,
        string reason,
        CancellationToken cancellationToken)
    {
        if (!_playerStatusStates.TryGetValue(session, out var state))
        {
            return false;
        }

        var admissionClaims = new ExactStatusDisconnectClaims();
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!state.RuntimeStatuses.TryGetValue(kind, out var current) ||
                current.StatusId != statusId ||
                current.ExpiresAt != expiresAt)
            {
                return false;
            }

            state.RuntimeStatuses.Remove(kind);
            RefreshSkillCastControlSnapshot(state);
            await PublishStatusSnapshotLockedAsync(
                session,
                state,
                now,
                reason,
                force: true,
                broadcast: true,
                cancellationToken,
                claimedDisconnects: admissionClaims);
            return true;
        }
        finally
        {
            state.Gate.Release();
            admissionClaims.CompleteAll(this);
        }
    }
}
