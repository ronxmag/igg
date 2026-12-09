using System.Collections.Concurrent;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game.WorldInstances;
using Godswar.Server.Networking;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

/// <summary>
/// ENDGAME (the admin 26 Nov): the Isles of the Titans' run state (map 41, on top of the Training Ground runtime): the
/// run's difficulty, the boss seal (three mini-bosses), the difficulty's HP and attack, and the bosses' class-skill
/// abilities (a windup with the class skill's own client visual, then a hit through the ordinary monster attack path).
/// </summary>
internal sealed partial class GameSessionRegistry
{
    private readonly ConcurrentDictionary<WorldInstanceId, ConcurrentDictionary<string, byte>> _titanMiniKills = new();
    private readonly Dictionary<WorldInstanceId, TitanCombatState> _titanCombat = [];

    private sealed class TitanCombatState
    {
        public Dictionary<uint, WonderlandCaster> Casters { get; } = [];
        public List<TitanScheduledCast> Due { get; } = [];
        public HashSet<uint> Casting { get; } = [];
    }

    private sealed record TitanScheduledCast(MonsterRuntimeSnapshot Source, WonderlandBossAbility Ability,
        float X, float Z, float AimX, float AimZ, int SelectedCharacterId, DateTimeOffset DueAt);

    /// <summary>The difficulty of a Titans run (null: not a Titans run, or not admitted yet).</summary>
    internal TitanIslesDifficulty? TitanIslesDifficultyOf(WorldInstanceId instanceId) =>
        _trainingAdmissions.TryGetValue(instanceId, out var admission) &&
        TitanIslesPolicy.TryGetByGroundKey(admission.Ground.Key, out var difficulty)
            ? difficulty
            : null;

    internal TitanIslesDifficulty? TitanIslesDifficultyOf(ClientSession session) =>
        TryGetSessionWorldInstanceId(session, out var instanceId) ? TitanIslesDifficultyOf(instanceId) : null;

    private void RecordTitanIslesKill(WorldInstanceId instanceId, byte mapId, uint objectId, string templateKey)
    {
        if (mapId != TitanIslesPolicy.MapId || !TitanIslesPolicy.IsMiniBoss(templateKey))
        {
            return;
        }
        var killed = _titanMiniKills.GetOrAdd(instanceId, _ => new(StringComparer.Ordinal));
        if (!killed.TryAdd(templateKey, 0))
        {
            return;
        }
        bool live;
        lock (_gate)
        {
            live = _trainingAdmissions.ContainsKey(instanceId) && !_trainingTerminations.ContainsKey(instanceId);
        }
        if (!live)
        {
            // The run ended (and ForgetTitanIslesRun may already have run) while this kill was recorded: drop the entry.
            _titanMiniKills.TryRemove(instanceId, out _);
            return;
        }
        var count = killed.Count;
        Console.WriteLine($"[titans] mini-boss slain instance={instanceId} object={objectId} template={templateKey} " +
            $"lords={count}/{TitanIslesPolicy.MiniBossKeys.Length}");
        var text = count >= TitanIslesPolicy.MiniBossKeys.Length
            ? "The Titans' seal breaks! The way to the ninth isle is open."
            : $"A Titan lord has fallen ({count} of {TitanIslesPolicy.MiniBossKeys.Length}).";
        BroadcastTitanIslesNote(instanceId, text);
    }

    private void BroadcastTitanIslesNote(WorldInstanceId instanceId, string text)
    {
        GameSessionContext[] members;
        lock (_gate)
        {
            members = _sessions.Values.Where(context => context.WorldReady && context.WorldInstanceId == instanceId).ToArray();
        }
        var packet = PacketBuilder.CenteredRedAnnouncement(text);
        foreach (var member in members)
        {
            // A cue only: a full queue skips it rather than disconnecting the player.
            if (member.Session.TryAdmitExactBatch([packet], out var write))
            {
                _ = write.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
            }
        }
    }

    /// <summary>Whether the session's run has slain all three mini-bosses (the boss isle's pads open).</summary>
    internal bool IsTitanIslesSealBroken(ClientSession session) =>
        TryGetSessionWorldInstanceId(session, out var instanceId) &&
        _titanMiniKills.TryGetValue(instanceId, out var killed) &&
        killed.Count >= TitanIslesPolicy.MiniBossKeys.Length;

    private void ForgetTitanIslesRun(WorldInstanceId instanceId)
    {
        _titanMiniKills.TryRemove(instanceId, out _);
        _titanFurthestIsle.TryRemove(instanceId, out _); // TITAN-FERRY
        lock (_gate)
        {
            _titanCombat.Remove(instanceId);
        }
    }

    /// <summary>Map 41: a monster's attack at the run's difficulty (attack % of the Trial numbers).</summary>
    internal MonsterCombatProfile ScaleTitanIslesProfile(WorldInstanceId instanceId, MonsterCombatProfile profile)
    {
        var difficulty = TitanIslesDifficultyOf(instanceId);
        if (difficulty is null)
        {
            return profile;
        }
        var percent = TitanIslesPolicy.AttackPercent(difficulty);
        return profile with
        {
            PhysicalAttack = TitanIslesPolicy.ScaleRating(profile.PhysicalAttack, percent),
            MagicAttack = TitanIslesPolicy.ScaleRating(profile.MagicAttack, percent)
        };
    }

    internal async Task AdvanceTitanIslesCombatAsync(WorldInstanceRuntime runtime, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (runtime.MapId != TitanIslesPolicy.MapId)
        {
            return;
        }
        var due = new List<TitanScheduledCast>();
        var cues = new List<(GameSessionContext Viewer, ReadOnlyMemory<byte>[] Packets)>();
        lock (_gate)
        {
            if (!_trainingAdmissions.TryGetValue(runtime.InstanceId, out var admission) || now >= admission.Deadline ||
                _trainingTerminations.ContainsKey(runtime.InstanceId))
            {
                _titanCombat.Remove(runtime.InstanceId);
                return;
            }
            if (!_titanCombat.TryGetValue(runtime.InstanceId, out var state))
            {
                _titanCombat[runtime.InstanceId] = state = new();
            }
            var targets = _sessions.Values.Where(context => context.WorldReady &&
                context.WorldInstanceId == runtime.InstanceId && context.Character.CurrentHp > 0 &&
                _playerLifeRevisions.ContainsKey(context.Session) &&
                IsCurrentAccountSession(context.AccountId, context.Session, context.Ownership)).ToArray();
            foreach (var monster in runtime.Map.SnapshotMonsters())
            {
                var abilities = TitanIslesPolicy.AbilitiesFor(monster.Definition.TemplateKey);
                if (abilities.Count == 0)
                {
                    continue;
                }
                if (!monster.IsAlive || !monster.IsSpawned)
                {
                    state.Casters.Remove(monster.ObjectId);
                    continue;
                }
                if (!state.Casters.TryGetValue(monster.ObjectId, out var caster))
                {
                    state.Casters.Add(monster.ObjectId, caster = new());
                }
                if ((monster.ControlsAt(now) & WonderlandSkillBlockingControls) != 0 ||
                    state.Casting.Contains(monster.ObjectId))
                {
                    continue; // stunned / silenced, or one windup at a time
                }
                var reach = abilities.Max(static ability => ability.Radius);
                var target = targets.Where(target => DistanceSquared(monster.X, monster.Z,
                        target.Character.PositionX, target.Character.PositionZ) <= reach * reach)
                    .OrderBy(target => DistanceSquared(monster.X, monster.Z,
                        target.Character.PositionX, target.Character.PositionZ)).FirstOrDefault();
                if (target is null)
                {
                    continue;
                }
                var ability = abilities.FirstOrDefault(ability =>
                    (!caster.ReadyAt.TryGetValue(ability.Key, out var ready) || ready <= now) &&
                    DistanceSquared(monster.X, monster.Z, target.Character.PositionX, target.Character.PositionZ) <=
                    ability.Radius * ability.Radius);
                if (ability is null)
                {
                    continue;
                }
                caster.ReadyAt[ability.Key] = now + ability.Cooldown;
                var cast = new TitanScheduledCast(monster, ability, monster.X, monster.Z,
                    target.Character.PositionX, target.Character.PositionZ, target.CharacterId, now + ability.Windup);
                state.Due.Add(cast);
                state.Casting.Add(monster.ObjectId);
                var visual = PacketBuilder.MonsterSkillCastVisual(monster.ObjectId, 0, ability.NativeSkillId,
                    monster.X, monster.Z, target.Character.PositionX, target.Character.PositionZ);
                var banner = PacketBuilder.CenteredRedAnnouncement(FormattableString.Invariant(
                    $"{monster.Definition.DisplayName} is casting {ability.Key} in {ability.Windup.TotalSeconds:0.0}s!"));
                foreach (var viewer in targets)
                {
                    cues.Add((viewer, TitanIslesPolicy.IsBoss(monster.Definition.TemplateKey)
                        ? [visual, banner]
                        : [visual]));
                }
            }
            for (var index = state.Due.Count - 1; index >= 0; index--)
            {
                if (state.Due[index].DueAt <= now)
                {
                    due.Add(state.Due[index]);
                    state.Due.RemoveAt(index);
                }
            }
            foreach (var cast in due)
            {
                state.Casting.Remove(cast.Source.ObjectId);
            }
        }

        foreach (var (viewer, packets) in cues)
        {
            // Cues only, never awaited: one slow socket must not hold up the instance tick (a full queue skips the cue).
            if (viewer.Session.TryAdmitExactBatch(packets, out var write))
            {
                _ = write.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
            }
        }

        foreach (var cast in due)
        {
            await ExecuteTitanIslesCastAsync(runtime, cast, now);
        }
    }

    private async Task ExecuteTitanIslesCastAsync(WorldInstanceRuntime runtime, TitanScheduledCast cast, DateTimeOffset now)
    {
        (GameSessionContext Context, long Life)[] targets;
        lock (_gate)
        {
            if (!runtime.Map.TryGetMonsterSnapshot(cast.Source.ObjectId, out var source) ||
                source.RuntimeInstanceId != cast.Source.RuntimeInstanceId ||
                source.SpawnGeneration != cast.Source.SpawnGeneration || !source.IsAlive || !source.IsSpawned ||
                (source.ControlsAt(now) & WonderlandSkillBlockingControls) != 0)
            {
                return;
            }
            targets = _sessions.Values.Where(target => target.WorldReady && target.WorldInstanceId == runtime.InstanceId &&
                    target.Character.CurrentHp > 0 &&
                    (cast.Ability.Shape != WonderlandAbilityShape.Single || target.CharacterId == cast.SelectedCharacterId) &&
                    WonderlandBossAbilityPolicy.InShape(cast.Ability, cast.X, cast.Z, cast.AimX, cast.AimZ,
                        target.Character.PositionX, target.Character.PositionZ) &&
                    _playerLifeRevisions.ContainsKey(target.Session))
                .Select(target => (target, _playerLifeRevisions[target.Session])).ToArray();
        }
        foreach (var target in targets)
        {
            MonsterRuntimeUpdate attack;
            lock (_gate)
            {
                if (!_playerLifeRevisions.TryGetValue(target.Context.Session, out var life) || life != target.Life ||
                    target.Context.Character.CurrentHp == 0)
                {
                    continue;
                }
                attack = BuildWonderlandAttack(target.Context, target.Life, cast.Source, cast.Ability, now,
                    deathBlast: false, groundFire: false);
            }
            Console.WriteLine($"[titans] ability {cast.Ability.Key} skill={cast.Ability.NativeSkillId} " +
                $"monster={cast.Source.Definition.TemplateKey} target={target.Context.CharacterId}");
            await ProcessScheduledWonderlandAttackAsync(runtime, attack, now);
        }
    }
}
