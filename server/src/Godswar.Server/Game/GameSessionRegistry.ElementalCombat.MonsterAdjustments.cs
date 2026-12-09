using Godswar.Server.Networking;
using Godswar.Server.State;
using Godswar.Server.World.Systems.Combat;

namespace Godswar.Server.Game;

internal sealed partial class GameSessionRegistry
{
    // Published monsters currently have no authoritative healing producer.
    // Wither remains stored/fenced so a future producer must opt in here.
    internal const bool PveMonsterHealingProducerAvailable = false;

    internal CombatTargetStats AdjustPveMonsterTargetStats(
        ClientSession routingSession,
        MonsterRuntimeSnapshot target,
        DateTimeOffset authoritativeAt,
        in CombatTargetStats original) =>
        // The encounter layer is applied after the shared elemental one so a
        // Wonderland boss keeps its authored level, defenses, per-mechanic
        // damage reduction and direct-rating accuracy.
        AdjustWonderlandMonsterTarget(
            routingSession,
            target,
            authoritativeAt,
            ApplyMonsterControlReduction(
                target,
                authoritativeAt,
                ApplyPveMonsterStatusAdjustment(
                    routingSession,
                    target,
                    authoritativeAt,
                    original)));

    // MONSTER-CONTROLS (8 Dec 2026): native controls on a monster keep their
    // Status.ini damage reduction (Shackle/Caged 75%), combined
    // multiplicatively like the Wonderland encounter reductions.
    private static CombatTargetStats ApplyMonsterControlReduction(
        MonsterRuntimeSnapshot target,
        DateTimeOffset authoritativeAt,
        CombatTargetStats original)
    {
        var physical = original.PhysicalDamageReductionBasisPoints;
        var magic = original.MagicDamageReductionBasisPoints;
        var any = false;
        foreach (var entry in target.Controls.Active(authoritativeAt))
        {
            if (entry.Definition.PhysicalDamageReductionBasisPoints > 0)
            {
                physical = CombineWonderlandReduction(physical, entry.Definition.PhysicalDamageReductionBasisPoints);
                any = true;
            }
            if (entry.Definition.MagicDamageReductionBasisPoints > 0)
            {
                magic = CombineWonderlandReduction(magic, entry.Definition.MagicDamageReductionBasisPoints);
                any = true;
            }
        }
        return any
            ? original with { PhysicalDamageReductionBasisPoints = physical, MagicDamageReductionBasisPoints = magic }
            : original;
    }

    private CombatTargetStats ApplyPveMonsterStatusAdjustment(
        ClientSession routingSession,
        MonsterRuntimeSnapshot target,
        DateTimeOffset authoritativeAt,
        in CombatTargetStats original)
    {
        if (!TryGetPveMonsterStatusForRead(
                routingSession,
                target,
                out var state))
        {
            return original;
        }

        lock (state.Gate)
        {
            var adjusted = state.Statuses.PreviewAdjustments(
                authoritativeAt.ToUnixTimeMilliseconds(),
                movementSpeed: 0,
                physicalDefense: Math.Max(
                    0,
                    original.PhysicalDefense),
                magicDefense: Math.Max(0, original.MagicDefense),
                hitRating: 0,
                healingReceived: 0);
            var weakness = state.SkillDebuffs.Amount(
                SkillHitDebuffKind.Weakness,
                authoritativeAt.ToUnixTimeMilliseconds());
            return original with
            {
                PhysicalDefense = ClampElementalCombatInt(
                    adjusted.PhysicalDefense),
                MagicDefense = ClampElementalCombatInt(
                    adjusted.MagicDefense),
                PhysicalDamageTakenIncreaseBasisPoints = Math.Max(
                    original.PhysicalDamageTakenIncreaseBasisPoints,
                    weakness),
                MagicDamageTakenIncreaseBasisPoints = Math.Max(
                    original.MagicDamageTakenIncreaseBasisPoints,
                    weakness)
            };
        }
    }

    internal MonsterCombatProfile AdjustPveMonsterAttackerProfile(
        ClientSession routingSession,
        MonsterRuntimeSnapshot source,
        DateTimeOffset authoritativeAt,
        in MonsterCombatProfile original) =>
        // The encounter layer is applied after the shared elemental one so a
        // Wonderland monster keeps its plan-authored level, attack ratings,
        // damage channel, range and boss flag. The captured attack calibration
        // then resolves those ratings against the exact capture evidence.
        AdjustWonderlandMonsterProfile(
            routingSession,
            source,
            authoritativeAt,
            ApplyPveMonsterStatusAdjustment(
                routingSession,
                source,
                authoritativeAt,
                original));

    private MonsterCombatProfile ApplyPveMonsterStatusAdjustment(
        ClientSession routingSession,
        MonsterRuntimeSnapshot source,
        DateTimeOffset authoritativeAt,
        in MonsterCombatProfile original)
    {
        if (!TryGetPveMonsterStatusForRead(
                routingSession,
                source,
                out var state))
        {
            return original;
        }

        lock (state.Gate)
        {
            var adjusted = state.Statuses.PreviewAdjustments(
                authoritativeAt.ToUnixTimeMilliseconds(),
                movementSpeed: 0,
                physicalDefense: 0,
                magicDefense: 0,
                hitRating: Math.Max(0, original.Hit),
                healingReceived: 0);
            var blinded = state.SkillDebuffs.Amount(
                SkillHitDebuffKind.Blinded,
                authoritativeAt.ToUnixTimeMilliseconds());
            return original with
            {
                Hit = Math.Max(0, ClampElementalCombatInt(adjusted.HitRating) - blinded)
            };
        }
    }

    internal CombatResolution AdjustPveOutgoingResolution(
        ClientSession sourceSession,
        GameCharacter sourceCharacter,
        MonsterRuntimeSnapshot target,
        CombatEventProvenance provenance,
        DateTimeOffset authoritativeAt,
        in CombatResolution original,
        ulong momentumReservationScopeId = 0)
    {
        if (!original.Hit ||
            original.Damage == 0 ||
            original.EventId == 0 ||
            provenance is not (
                CombatEventProvenance.DirectBasicAttack or
                CombatEventProvenance.DirectSkill))
        {
            return original;
        }

        GameSessionContext source;
        ElementalCombatSessionState sourceState;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sourceSession, out source!) ||
                !source.WorldReady ||
                !ReferenceEquals(source.Character, sourceCharacter) ||
                source.CharacterId != sourceCharacter.Id ||
                source.MapId != target.Definition.MapId ||
                source.WorldInstanceId == default ||
                !IsCurrentAccountSession(
                    source.AccountId,
                    sourceSession,
                    source.Ownership) ||
                !TryGetElementalCombatSession(
                    sourceSession,
                    new ElementalCombatSessionFence(
                        source.CharacterId,
                        source.MapId,
                        source.Ownership),
                    out sourceState))
            {
                return original;
            }
        }

        lock (sourceState.Gate)
        {
            var combatEvent = new DeterministicCombatEventContext(
                original.EventId,
                source.MapId,
                source.CharacterId,
                target.ObjectId,
                authoritativeAt.ToUnixTimeMilliseconds(),
                provenance,
                Committed: false,
                IsPvp: false,
                default);
            var adjusted = ElementalResonanceExecutionPolicy
                .AdjustOutgoingDirectDamage(
                    combatEvent,
                    sourceCharacter.ElementalEquipment,
                    sourceState.Resonance,
                    original.Damage,
                    target.CurrentHealth,
                    target.MaximumHealth,
                    momentumReservationScopeId);
            return original with
            {
                Damage = checked((uint)Math.Clamp(
                    adjusted.AdjustedDamage,
                    0,
                    uint.MaxValue))
            };
        }
    }

    private bool TryGetPveMonsterStatusForRead(
        ClientSession routingSession,
        MonsterRuntimeSnapshot monster,
        out PveMonsterElementalState state)
    {
        state = null!;
        GameSessionContext route;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(routingSession, out route!) ||
                !route.WorldReady ||
                route.MapId != monster.Definition.MapId ||
                !IsCurrentAccountSession(
                    route.AccountId,
                    routingSession,
                    route.Ownership))
            {
                return false;
            }
        }

        var key = new PveMonsterElementalKey(
            route.WorldInstanceId,
            monster.ObjectId);
        return _pveMonsterElementalStates.TryGetValue(key, out state!) &&
            state.Identity.MapId == monster.Definition.MapId &&
            state.Identity.SpawnGeneration == monster.SpawnGeneration &&
            state.Identity.RuntimeInstanceId == monster.RuntimeInstanceId;
    }

    private static int ClampElementalCombatInt(long value) =>
        checked((int)Math.Clamp(value, 0, int.MaxValue));
}
