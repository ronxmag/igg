using Godswar.Server.Game;
using Godswar.Server.World.Systems.Monsters;

namespace Godswar.Server.ProtocolChecks;

// IG3: the GM world-boss controls (respawn now / reset timer) behave the same in both monster runtimes, and a forced
// respawn of a boss under attack is not undone by a hit landing between the request and the next tick.
internal static partial class MonsterEcsParityChecks
{
    internal static void CheckWorldBossAdminControlsParity()
    {
        var definition = CreateMonster(10013, 100f, 50f);
        var legacy = new MonsterMapRuntime(0, [definition], Start);
        var ecs = new EcsMonsterMapRuntime(0, [definition], Start);
        var target = new MonsterCombatTarget(CharacterId: 731, X: definition.X + 2f, Z: definition.Z, IsAlive: true);

        // in combat
        Check.True(legacy.TryApplyDamage(definition.ObjectId, 7, 731, Start, out _), "legacy hit accepted");
        Check.True(ecs.TryApplyDamage(definition.ObjectId, 7, 731, Start, out _), "ECS hit accepted");
        var now = Start;
        AssertTickEqual(legacy.Advance(now, [target]), ecs.Advance(now, [target]), "IG3 combat start");

        // a dead-only control refuses a live monster; the retire is taken even when another hit lands first
        Check.True(!legacy.TryScheduleRespawn(definition.ObjectId, now), "legacy: no schedule for a live monster");
        Check.True(!ecs.TryScheduleRespawn(definition.ObjectId, now), "ECS: no schedule for a live monster");
        Check.True(legacy.TryRetireForRespawn(definition.ObjectId), "legacy retire request");
        Check.True(ecs.TryRetireForRespawn(definition.ObjectId), "ECS retire request");
        Check.True(legacy.TryApplyDamage(definition.ObjectId, 7, 731, now, out _), "legacy hit after the request");
        Check.True(ecs.TryApplyDamage(definition.ObjectId, 7, 731, now, out _), "ECS hit after the request");
        now += MonsterMapRuntime.TickInterval;
        AssertTickEqual(legacy.Advance(now, [target]), ecs.Advance(now, [target]), "IG3 forced retire tick");
        Check.True(legacy.TryGetSnapshot(definition.ObjectId, out var retired) && !retired.IsAlive && !retired.IsSpawned,
            "the forced retire despawns the monster on the next tick");
        now += MonsterMapRuntime.TickInterval;
        AssertTickEqual(legacy.Advance(now, [target]), ecs.Advance(now, [target]), "IG3 fresh return tick");
        AssertSnapshotsEqual(legacy, ecs, "IG3 fresh return snapshot");
        Check.True(legacy.TryGetSnapshot(definition.ObjectId, out var back) && back.IsAlive &&
            back.CurrentHealth == back.MaximumHealth, "it comes back alive at full health");

        // dead: reset the timer far out, then bring it back now
        Check.True(legacy.TryApplyDamage(definition.ObjectId, uint.MaxValue, 731, now, out _), "legacy lethal hit");
        Check.True(ecs.TryApplyDamage(definition.ObjectId, uint.MaxValue, 731, now, out _), "ECS lethal hit");
        AssertTickEqual(legacy.Advance(now), ecs.Advance(now), "IG3 death");
        var far = now + TimeSpan.FromHours(12);
        Check.True(legacy.TryScheduleRespawn(definition.ObjectId, far), "legacy reset timer");
        Check.True(ecs.TryScheduleRespawn(definition.ObjectId, far), "ECS reset timer");
        Check.True(!legacy.TryRetireForRespawn(definition.ObjectId), "legacy: no retire for a dead monster");
        now += MonsterMapRuntime.DefaultRespawnDelay + MonsterMapRuntime.DefaultCorpseDespawnDelay;
        AssertTickEqual(legacy.Advance(now), ecs.Advance(now), "IG3 corpse leaves, boss stays away");
        AssertTickEqual(legacy.Advance(now + MonsterMapRuntime.TickInterval), ecs.Advance(now + MonsterMapRuntime.TickInterval),
            "IG3 still away");
        Check.True(legacy.TryGetSnapshot(definition.ObjectId, out var away) && !away.IsAlive && away.RespawnAt == far,
            "the reset timer holds past the normal respawn delay");
        now += MonsterMapRuntime.TickInterval * 2;
        Check.True(legacy.TryScheduleRespawn(definition.ObjectId, now), "legacy respawn now");
        Check.True(ecs.TryScheduleRespawn(definition.ObjectId, now), "ECS respawn now");
        AssertTickEqual(legacy.Advance(now), ecs.Advance(now), "IG3 respawn now");
        AssertSnapshotsEqual(legacy, ecs, "IG3 respawn-now snapshot");
        Check.True(legacy.TryGetSnapshot(definition.ObjectId, out var now2) && now2.IsAlive, "respawn now brings it back");
    }
    // Review round 1: a retire asked for and then overtaken by a kill must not retire the boss's next natural spawn.
    internal static void CheckWorldBossRetireThenKillParity()
    {
        var definition = CreateMonster(10013, 100f, 50f);
        var legacy = new MonsterMapRuntime(0, [definition], Start);
        var ecs = new EcsMonsterMapRuntime(0, [definition], Start);
        Check.True(legacy.TryRetireForRespawn(definition.ObjectId) && ecs.TryRetireForRespawn(definition.ObjectId), "retire requests");
        Check.True(legacy.TryApplyDamage(definition.ObjectId, uint.MaxValue, 731, Start, out _), "legacy lethal hit");
        Check.True(ecs.TryApplyDamage(definition.ObjectId, uint.MaxValue, 731, Start, out _), "ECS lethal hit");
        AssertTickEqual(legacy.Advance(Start), ecs.Advance(Start), "IG3 kill after a retire request");
        AssertTickEqual(legacy.Advance(Start + MonsterMapRuntime.DefaultCorpseDespawnDelay),
            ecs.Advance(Start + MonsterMapRuntime.DefaultCorpseDespawnDelay), "IG3 corpse leaves");
        var back = Start + MonsterMapRuntime.DefaultRespawnDelay;
        AssertTickEqual(legacy.Advance(back), ecs.Advance(back), "IG3 natural return");
        var next = back + MonsterMapRuntime.TickInterval;
        AssertTickEqual(legacy.Advance(next), ecs.Advance(next), "IG3 tick after the return");
        AssertSnapshotsEqual(legacy, ecs, "IG3 after the return");
        Check.True(ecs.TryGetSnapshot(definition.ObjectId, out var s) && s.IsAlive && s.IsSpawned,
            "the natural return is not retired by the old request");
    }
}
