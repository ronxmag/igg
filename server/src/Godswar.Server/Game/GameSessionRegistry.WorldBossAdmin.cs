using System.Text.Json.Nodes;
using Godswar.Server.Application.Operators;
using Godswar.Server.Application.World;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game.WorldInstances;

namespace Godswar.Server.Game;

/// <summary>
/// IG3 (the admin 25 Nov: "options to refresh/respawn a world boss. Add gui in server editor too"): the editor's World
/// bosses page and the GM controls behind it.
/// <list type="bullet">
/// <item><c>GET /admin/world-bosses</c>: every catalogue world boss with its map, whether the map is running, each
/// open-world copy of the map (alive, health, position, in combat, return time) and the running timer
/// (faction_area_experience_control: the camp that holds the area bonus, when the bonus ends and when the boss returns).</item>
/// <item><c>POST /admin/world-boss/respawn {actor, map, force}</c>: a dead boss comes back now; a live one is retired
/// and comes back fresh at full health (refused while it is fighting unless <c>force</c>). The stored return is set to
/// now.</item>
/// <item><c>POST /admin/world-boss/reset-timer {actor, map}</c>: a dead boss's countdown starts again from now (its
/// full interval). Refused while the boss is up.</item>
/// </list>
/// IG3B (the admin 25 Nov: "No, keep the bonus's original end time."): neither control changes the killers' area EXP bonus;
/// it keeps its original end (expires_at). Only the boss's return moves (respawn_at), which a restart reads back.
/// Monster state changes only through each map's world owner; the timer row is one guarded UPDATE; every call is
/// written to the operator log. The return itself is the normal respawn path, so the respawn notice is unchanged.
/// </summary>
internal sealed partial class GameSessionRegistry
{
    internal const string WorldBossesPath = "/admin/world-bosses";
    internal const string WorldBossRespawnPath = "/admin/world-boss/respawn";
    internal const string WorldBossResetTimerPath = "/admin/world-boss/reset-timer";

    private async Task<OperatorAdminResponse> HandleWorldBossListAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var timers = await ReadWorldBossTimersAsync(now, cancellationToken);
        var bosses = new JsonArray();
        foreach (var boss in _gameplayCatalogs.WorldBosses.Definitions.OrderBy(static b => b.MapId))
        {
            var copies = new JsonArray();
            foreach (var runtime in OpenWorldRuntimes(boss.MapId))
            {
                IReadOnlyList<MonsterRuntimeSnapshot> found;
                try
                {
                    found = InvokeWorldOwner(runtime, map => map.SnapshotMonsters()
                        .Where(m => string.Equals(m.Definition.TemplateKey, boss.TemplateKey, StringComparison.Ordinal))
                        .ToArray(), cancellationToken);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    copies.Add(new JsonObject { ["instance"] = runtime.InstanceId.ToString(), ["error"] = error.GetType().Name });
                    continue;
                }

                foreach (var m in found)
                {
                    copies.Add(new JsonObject
                    {
                        ["instance"] = runtime.InstanceId.ToString(),
                        ["object"] = m.Definition.ObjectId,
                        ["alive"] = m.IsAlive && m.IsSpawned,
                        ["hp"] = m.CurrentHealth,
                        ["maxHp"] = m.MaximumHealth,
                        ["x"] = Math.Round(m.X),
                        ["z"] = Math.Round(m.Z),
                        ["inCombat"] = WorldBossInCombat(m),
                        ["respawnAt"] = m.RespawnAt?.ToUniversalTime().ToString("O")
                    });
                }
            }

            var timer = timers?.FirstOrDefault(t => t.MapId == boss.MapId &&
                string.Equals(t.BossTemplateKey, boss.TemplateKey, StringComparison.Ordinal));
            bosses.Add(new JsonObject
            {
                ["map"] = boss.MapId,
                ["scene"] = boss.SceneKey,
                ["place"] = WorldBossNoticePolicy.MapName(boss.SceneKey),
                ["template"] = boss.TemplateKey,
                ["name"] = boss.DisplayName,
                ["intervalSeconds"] = (long)_gameplayCatalogs.WorldBosses.ResolveRespawnInterval(boss.MapId, boss.TemplateKey,
                    WorldBossCatalog.DefaultRespawnInterval).TotalSeconds,
                ["loaded"] = OpenWorldRuntimes(boss.MapId).Any(),
                ["placed"] = await WorldBossIsPlacedAsync(boss, cancellationToken),
                ["copies"] = copies,
                ["timer"] = timer is null ? null : new JsonObject
                {
                    ["camp"] = timer.ControllingCamp,
                    ["bonusBasisPoints"] = timer.BonusBasisPoints,
                    ["since"] = timer.ActivatedAtUtc.ToString("O"),
                    ["returnsAt"] = timer.ReturnsAtUtc.ToString("O"),  // IG3B: the boss's return (GM-moved or natural)
                    ["bonusUntil"] = timer.ExpiresAtUtc.ToString("O"), // IG3B: the area bonus's own end, never moved by a GM
                    ["bonusActive"] = timer.ExpiresAtUtc > now
                }
            });
        }

        return new(200, new JsonObject
        {
            ["now"] = now.ToString("O"),
            ["database"] = WorldBossAdmin.Store is not null && timers is not null,
            ["bosses"] = bosses
        }.ToJsonString());
    }

    private async Task<OperatorAdminResponse> HandleWorldBossControlAsync(
        string path,
        JsonObject body,
        string actor,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 64)
        {
            return Error(400, "actor (1-64 characters) is required");
        }

        var mapNumber = Int(body, "map");
        if (mapNumber is null or < 0 or > short.MaxValue ||
            !_gameplayCatalogs.WorldBosses.TryGet((short)mapNumber, out var boss))
        {
            return Error(404, "map has no world boss");
        }

        var store = WorldBossAdmin.Store;
        if (store is null)
        {
            return Error(503, "the world-boss timers need the database");
        }

        var force = body["force"] is JsonValue f && f.TryGetValue<bool>(out var forced) && forced;
        var respawn = path == WorldBossRespawnPath;
        var what = respawn ? "respawn" : "reset-timer";
        var who = actor.StartsWith("web:", StringComparison.Ordinal) ? actor : "web:" + actor;
        var now = DateTimeOffset.UtcNow;
        var interval = _gameplayCatalogs.WorldBosses.ResolveRespawnInterval(boss.MapId, boss.TemplateKey,
            WorldBossCatalog.DefaultRespawnInterval);

        // Look first (refusals change nothing anywhere). Every copy is read on its own: a busy map is skipped, not fatal.
        var states = new List<(WorldInstanceRuntime Runtime, MonsterRuntimeSnapshot Boss)>();
        var unreadable = 0;
        foreach (var runtime in OpenWorldRuntimes(boss.MapId))
        {
            try
            {
                var found = InvokeWorldOwner(runtime, map => map.SnapshotMonsters()
                    .Where(m => string.Equals(m.Definition.TemplateKey, boss.TemplateKey, StringComparison.Ordinal))
                    .ToArray(), cancellationToken);
                states.AddRange(found.Select(m => (runtime, m)));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                unreadable++;
                Console.WriteLine($"[world-boss-admin] copy unreadable map={boss.MapId}: {error.GetType().Name}");
            }
        }

        var timers = await store.ReadTimersAsync(now, cancellationToken);
        // IG3B: "running" = the boss's return is still ahead (a row can now outlive it while only its area bonus runs)
        var running = timers.Any(t => t.MapId == boss.MapId &&
            string.Equals(t.BossTemplateKey, boss.TemplateKey, StringComparison.Ordinal) && t.ReturnsAtUtc > now);
        var alive = states.Where(static s => s.Boss.IsAlive && s.Boss.IsSpawned).ToArray();
        string? refusal = null;
        if (unreadable > 0) refusal = "a copy of the map did not answer; try again in a moment";
        else if (respawn && alive.Any(static s => WorldBossInCombat(s.Boss)) && !force) refusal = boss.DisplayName + " is fighting players now";
        else if (respawn && alive.Length == 0 && states.Count == 0 && !running) refusal = boss.DisplayName + " has nothing to bring back: no copy of it is waiting and no countdown is stored";
        else if (!respawn && alive.Length > 0) refusal = boss.DisplayName + " is up; there is no countdown to reset";
        else if (!respawn && !running) refusal = boss.DisplayName + " has no stored countdown, so a new one would not survive a restart";
        if (refusal is not null)
        {
            await LogWorldBossAdminAsync(who, what, boss, "refused: " + refusal, cancellationToken);
            return Error(409, refusal);
        }

        // Act: monsters first (each copy decides inside its own owner, so a boss killed since the look is scheduled,
        // not retired), then the stored timer. A copy that fails is reported; nothing is retried here.
        var endsAt = respawn ? now : now + interval;
        var changed = 0;
        var failed = 0;
        foreach (var (runtime, monster) in states)
        {
            var objectId = monster.Definition.ObjectId;
            try
            {
                // authoritative: waits for the owner's answer, so a slow map is never reported as unchanged
                var done = InvokeWorldOwnerAuthoritativeMutation(runtime, map => respawn
                    ? map.RetireMonsterForRespawn(objectId) || map.ScheduleMonsterRespawn(objectId, endsAt)
                    : map.ScheduleMonsterRespawn(objectId, endsAt));
                if (done) changed++;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                failed++;
                Console.WriteLine($"[world-boss-admin] copy not changed map={boss.MapId}: {error.GetType().Name}");
            }
        }

        var timerMoved = false;
        var timerFailed = false;
        if (running)
        {
            try { timerMoved = await store.SetTimerEndAsync(boss.MapId, boss.TemplateKey, endsAt, now, cancellationToken); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                timerFailed = true;                  // the monsters already changed: say so and log it, never hide it
                Console.WriteLine($"[world-boss-admin] timer not moved map={boss.MapId}: {error.Message}");
            }
        }

        var bonus = timers.FirstOrDefault(t => t.MapId == boss.MapId &&
            string.Equals(t.BossTemplateKey, boss.TemplateKey, StringComparison.Ordinal))?.ExpiresAtUtc;
        var detail = $"map={boss.MapId} boss={boss.TemplateKey} copies={states.Count} changed={changed} failed={failed} timer={(timerMoved ? endsAt.ToString("O") : timerFailed ? "failed" : "none")} bonus-until={(bonus is { } b ? b.ToString("O") : "none")} (unchanged) force={force}";
        await LogWorldBossAdminAsync(who, what, boss, detail, cancellationToken);
        // IG3B: the area bonus keeps its original end, so nobody's on-screen EXP status changes here (no status refresh).

        if (changed == 0 && !timerMoved)
        {
            return Error(409, boss.DisplayName + " did not change (it may have been killed or come back meanwhile); refresh and try again");
        }

        return new(200, new JsonObject
        {
            ["ok"] = true,
            ["boss"] = boss.DisplayName,
            ["map"] = boss.MapId,
            ["copies"] = states.Count,
            ["changed"] = changed,
            ["failed"] = failed,
            ["timerMoved"] = timerMoved,
            ["timerFailed"] = timerFailed,
            ["returnsAt"] = endsAt.ToString("O"),
            ["bonusUntil"] = bonus?.ToString("O"), // IG3B: unchanged
            ["loaded"] = states.Count > 0
        }.ToJsonString());
    }

    private static async Task LogWorldBossAdminAsync(string who, string what, WorldBossDefinition boss, string detail,
        CancellationToken cancellationToken)
    {
        Console.WriteLine($"[world-boss-admin] {what} actor={who} {detail}");
        if (OperatorControls.Store is not { } log) return;
        try { await log.LogAsync(0, who, "world-boss/" + what, boss.DisplayName, detail, cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException) { Console.WriteLine($"[admin] log row failed: {error.Message}"); }
    }

    /// <summary>Whether the map's published spawns (with the GM monster overrides) place this boss. Null = unknown.</summary>
    private async Task<bool?> WorldBossIsPlacedAsync(WorldBossDefinition boss, CancellationToken cancellationToken)
    {
        if (WorldBossAdmin.Content is not { } content) return null;
        try
        {
            var map = await content.ReadMapAsync(boss.MapId, cancellationToken);
            // the published map is held in memory; the GM monster overrides change hot, so nothing is cached here
            // GM rows may use the templates the gameplay catalogue lists for the map (as the map entry does)
            var keys = _gameplayCatalogs.Content.MonsterTemplates
                .Where(t => t.SourceMapId == boss.MapId && !t.IsPet)
                .Select(static t => t.TemplateKey)
                .ToHashSet(StringComparer.Ordinal);
            return MonsterOverridePolicy.Apply(map.Monsters, boss.MapId, keys)
                .Any(m => string.Equals(m.TemplateKey, boss.TemplateKey, StringComparison.Ordinal));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.WriteLine($"[world-boss-admin] spawns of map {boss.MapId} unreadable: {error.Message}");
            return null;
        }
    }

    private static bool WorldBossInCombat(MonsterRuntimeSnapshot monster) =>
        monster.IsAlive && monster.CombatPhase is MonsterCombatPhase.Chasing or MonsterCombatPhase.Attacking;

    private IEnumerable<WorldInstanceRuntime> OpenWorldRuntimes(short mapId) =>
        WorldInstances.Snapshot().Where(r => r.MapId == mapId && r.Kind == InstanceKind.OpenWorld &&
            r.Descriptor.LifecycleState != WorldInstanceLifecycleState.Closed);

    private static async Task<IReadOnlyList<WorldBossAdminTimer>?> ReadWorldBossTimersAsync(
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (WorldBossAdmin.Store is not { } store) return null;
        try { return await store.ReadTimersAsync(now, cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.WriteLine($"[world-boss-admin] timers unreadable: {error.Message}");
            return null;
        }
    }

    private readonly object _bossLinesGate = new();
    private readonly Dictionary<byte, (DateTimeOffset At, IReadOnlyList<string> Lines)> _bossLinesCache = new();

    /// <summary>
    /// The lines of the GMs' <c>/bosses</c> (IG3A: GM only; for players the line is ordinary chat), one per world boss
    /// that appears on this server: up (with where it stands only on the asking GM's own or neutral lands, as the appear
    /// notice is sent), when it returns (relative time, so time zones do not matter; IG3B: the GM-moved return when one
    /// is set), or up since nobody has opened its map. Shared for a few seconds per faction, so several GMs asking at once
    /// cost the boss maps one look.
    /// </summary>
    internal async Task<IReadOnlyList<string>> WorldBossTimerLinesAsync(byte camp, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_bossLinesGate)
        {
            if (_bossLinesCache.TryGetValue(camp, out var cached) && now - cached.At < TimeSpan.FromSeconds(5))
                return cached.Lines;
        }

        var timers = await ReadWorldBossTimersAsync(now, cancellationToken);
        var lines = new List<string>();
        foreach (var boss in _gameplayCatalogs.WorldBosses.Definitions.OrderBy(static b => b.MapId))
        {
            if (await WorldBossIsPlacedAsync(boss, cancellationToken) == false)
            {
                continue;                                    // no spawn point: it never appears, so it is not listed
            }

            MonsterRuntimeSnapshot[] found = [];
            var opened = false;
            var unknown = false;
            foreach (var runtime in OpenWorldRuntimes(boss.MapId))
            {
                opened = true;
                try
                {
                    found = [.. found, .. InvokeWorldOwner(runtime, map => map.SnapshotMonsters()
                        .Where(m => string.Equals(m.Definition.TemplateKey, boss.TemplateKey, StringComparison.Ordinal))
                        .ToArray(), cancellationToken)];
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    unknown = true;
                    Console.WriteLine($"[world-boss-timers] map {boss.MapId} unreadable: {error.GetType().Name}");
                }
            }

            var timer = timers?.FirstOrDefault(t => t.MapId == boss.MapId &&
                string.Equals(t.BossTemplateKey, boss.TemplateKey, StringComparison.Ordinal));
            var up = found.FirstOrDefault(static m => m.IsAlive && m.IsSpawned);
            var returns = (timer is { } t && t.ReturnsAtUtc > now ? t.ReturnsAtUtc : (DateTimeOffset?)null) ?? found.Where(static m => m.RespawnAt is not null).Select(static m => m.RespawnAt!.Value)
                .DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            string state;
            if (unknown && up is null) state = "unknown right now, ask again in a moment";
            else if (up is not null)
                state = WorldBossNoticePolicy.Reaches(boss.MapId, camp) ? $"up at ({Math.Round(up.X):0}, {Math.Round(up.Z):0})" : "up";
            else if (returns > now + TimeSpan.FromDays(7)) state = "not back yet";
            else if (returns > now) state = "back in " + WorldBossWait(returns - now);
            else if (!opened) state = "up (nobody has been there since the server started)";
            else state = "returning now";
            var name = WorldBossNoticePolicy.Clean(boss.DisplayName.Replace("[BOSS]", string.Empty, StringComparison.OrdinalIgnoreCase));
            var line = $"{name} - {WorldBossNoticePolicy.Clean(WorldBossNoticePolicy.MapName(boss.SceneKey))}: {state}";
            lines.Add(line.Length <= 255 ? line : line[..255]);
        }

        lock (_bossLinesGate)
        {
            _bossLinesCache[camp] = (now, lines);
        }

        return lines;
    }

    internal static string WorldBossWait(TimeSpan wait)
    {
        if (wait < TimeSpan.FromMinutes(1)) return "under a minute";
        var hours = (int)wait.TotalHours;
        var minutes = wait.Minutes;
        return hours > 0 ? $"{hours} h {minutes} min" : $"{minutes} min";
    }
}
