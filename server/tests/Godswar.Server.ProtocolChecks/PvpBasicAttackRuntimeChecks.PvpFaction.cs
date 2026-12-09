using Godswar.Server.Application.Characters;
using Godswar.Server.Application.Finalise2;
using Godswar.Server.Application.Rates;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Game;
using Godswar.Server.Networking;
using Godswar.Server.State;
using Godswar.Server.World.Systems.Combat;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// PVP-FACTION (K, the admin 8 Dec 2026: "should never be able to hurt own faction unless in duel arena battle zone which
/// is the ring area"). Every PvP DoT tick is admitted again (G1); the map switches are enforced by the server (F1); a
/// peace item protects on every path (F2); ring controls end when either player leaves the ring (G2); the ring is the
/// hot row pvp.duel_arena with GODSWAR_DUEL_ARENA_PVP=0 as the forced-off fallback (G3); pvp.skills text (F3).
/// </summary>
internal static partial class PvpBasicAttackRuntimeChecks
{
    public const string PvpFactionCheckName =
        "PVP-FACTION: DoT ticks and ring controls follow the PvP gate; map switches, peace items and pvp.duel_arena";

    // The Arena combat floor (the Gatekeeper arrival) and the waiting area (the Transporter arrival), map 57.
    private const float RingX = -5f, RingZ = 32f, WaitX = -104f, WaitZ = 96f;

    public static async Task RunPvpFactionAsync()
    {
        try
        {
            CheckDuelArenaRateRow();
            CheckPvpSkillsDescription();
            CheckLedgerAndBurnRemoval();
            foreach (var mode in new[] { PlayerRuntimeMode.Legacy, PlayerRuntimeMode.Ecs })
            {
                ServerRates.ResetToDefaults();
                ArenaFeatureGates.Override = null;
                await CheckMapSwitchAndPeaceAdmissionAsync(mode);
                await CheckCrossFactionDotAsync(mode);
                await CheckRingDotAsync(mode);
                await CheckRingControlsAsync(mode);
            }
        }
        finally
        {
            ServerRates.ResetToDefaults();
            ArenaFeatureGates.Override = null;
        }
    }

    private static void CheckDuelArenaRateRow()
    {
        ServerRates.ResetToDefaults();
        ArenaFeatureGates.Override = null;
        var row = ServerRateCatalog.Definitions.Single(d => d.Key == FactionPvpRules.DuelArenaKey);
        Check.True(row.Category == FactionPvpRules.Category && row.DefaultValue == 1m && row.MinimumValue == 0m &&
                   row.MaximumValue == 1m, "pvp.duel_arena is a 0/1 PvP row that defaults to on (live's behaviour)");
        var saved = Environment.GetEnvironmentVariable(ArenaFeatureGates.DuelArenaVariable);
        try
        {
            Environment.SetEnvironmentVariable(ArenaFeatureGates.DuelArenaVariable, null);
            Check.True(ArenaFeatureGates.DuelArenaPvp, "env unset + row default: the ring is on");
            Environment.SetEnvironmentVariable(ArenaFeatureGates.DuelArenaVariable, "1");
            Check.True(ArenaFeatureGates.DuelArenaPvp, "env 1 (live's drop-in) + row 1: the ring is on");
            InstallRates((FactionPvpRules.DuelArenaKey, 0m));
            Check.True(!ArenaFeatureGates.DuelArenaPvp, "row 0 turns the ring off hot, even with env 1");
            Check.True(DuelArenaPkMode.For(new GameCharacter { CurrentMap = DuelArenaCombatArea.MapId }) is null,
                "row 0: map 57 keeps the captured PK byte");
            ServerRates.ResetToDefaults();
            Environment.SetEnvironmentVariable(ArenaFeatureGates.DuelArenaVariable, "0");
            Check.True(!ArenaFeatureGates.DuelArenaPvp, "env 0 forces the ring off whatever the row says");
            ArenaFeatureGates.Override = true;
            Check.True(ArenaFeatureGates.DuelArenaPvp, "the check override still wins");
        }
        finally
        {
            ArenaFeatureGates.Override = null;
            Environment.SetEnvironmentVariable(ArenaFeatureGates.DuelArenaVariable, saved);
            ServerRates.ResetToDefaults();
        }
    }

    private static void CheckPvpSkillsDescription()
    {
        var row = ServerRateCatalog.Definitions.Single(d => d.Key == Finalise2RateKeys.PvpSkills);
        Check.True(!row.Description.Contains("not built", StringComparison.OrdinalIgnoreCase) &&
                   row.Description.Contains("area", StringComparison.OrdinalIgnoreCase) &&
                   row.Description.Contains("ring", StringComparison.OrdinalIgnoreCase),
            "pvp.skills describes area, cast-time and control skills as built (F3)");
    }

    private static void CheckLedgerAndBurnRemoval()
    {
        Check.True(SkillDamageOverTimeCatalog.TryGet(63, out var bleed), "Bleeding definition exists");
        var ledger = new SkillDamageOverTimeLedger(1);
        Check.True(ledger.TryApply(bleed, 11, 1, 0, 100), "ledger takes a DoT");
        Check.Equal(0, ledger.RemoveSource(12), "another source removes nothing");
        Check.Equal(1, ledger.RemoveSource(11), "the source's DoT is removed");
        Check.Equal(0, ledger.CollectDue(long.MaxValue / 2).Count, "no tick after removal");

        var statuses = new ElementalStatusState(1);
        Check.True(statuses.TryApply(new ElementalEffectApplication(
                ElementKind.Fire, ElementalEffectKind.Burn, 21, 1, 5, 0, 4_000, 1_000, 10_000, 0, 400, 4,
                CombatEventProvenance.ElementalStatus)), "Burn applies");
        Check.True(!statuses.RemoveBurnFromSource(22), "another source's Burn is kept");
        Check.True(statuses.RemoveBurnFromSource(21), "the source's Burn is removed");
        Check.Equal(0, statuses.CollectDuePeriodicDamage(10_000).Count, "no Burn tick after removal");
    }

    private static async Task CheckMapSwitchAndPeaceAdmissionAsync(PlayerRuntimeMode mode)
    {
        await using var a = await RuntimePolicySessionSocket.CreateAsync();
        await using var b = await RuntimePolicySessionSocket.CreateAsync();
        var registry = Registry(mode);
        var spartan = FactionPlayer(4_801, GameDefaults.SpartaCamp, 7, 0f, 0f);
        var athenian = FactionPlayer(4_802, GameDefaults.AthensCamp, 7, 1f, 0f);
        BindOwned(registry, a.Session, spartan);
        BindOwned(registry, b.Session, athenian);
        var now = DateTimeOffset.UtcNow;

        // F1: pvp.open_world off refuses cross-faction hits on a MapMode-0 field map; on admits them.
        InstallRates((FactionPvpRules.OpenWorldKey, 0m));
        var off = registry.EvaluatePlayerPvpAdmission(spartan, athenian, now);
        Check.True(!off.Allowed && off.Failure == PvpEligibilityFailure.SafeZone,
            $"{mode}: pvp.open_world off refuses the other faction on Olympia (F1)");
        InstallRates((FactionPvpRules.OpenWorldKey, 1m));
        Check.True(registry.EvaluatePlayerPvpAdmission(spartan, athenian, now).Allowed,
            $"{mode}: pvp.open_world on admits the other faction on Olympia (live today)");
        Check.True(!registry.EvaluatePlayerPvpAdmission(spartan,
                FactionPlayer(4_803, GameDefaults.SpartaCamp, 7, 1f, 0f), now).Allowed,
            $"{mode}: the same faction is refused on Olympia");

        // Splash (elemental resonance) picks its extra player targets through the same gate: a Sparta bystander next
        // to the Athenian target is never a candidate outside the ring; an Athens bystander is.
        await using var c = await RuntimePolicySessionSocket.CreateAsync();
        await using var d = await RuntimePolicySessionSocket.CreateAsync();
        BindOwned(registry, c.Session, FactionPlayer(4_808, GameDefaults.SpartaCamp, 7, 1.5f, 0f));
        BindOwned(registry, d.Session, FactionPlayer(4_809, GameDefaults.AthensCamp, 7, 1.5f, 0.5f));
        var splash = SplashCandidateIds(registry, a.Session, b.Session, now);
        Check.True(!splash.Contains(4_808) && splash.Contains(4_809),
            $"{mode}: splash never picks a same-faction bystander outside the ring; the other faction is picked");

        // F1: a MapMode-0 map outside the faction PvP families is refused even with every switch on.
        using (PvpFactionTestRates.FactionPvpOn())
        {
            var colosseum = PvpWorldAuthorityCatalog.Create(GameplayContentTestFixtures.Published);
            Check.True(!colosseum.IsSafeZone(46), "fixture: Colosseum 46 is MapMode 0");
            Check.True(!colosseum.EvaluateOpposingFaction(
                    FactionPlayer(4_804, GameDefaults.SpartaCamp, 46, 0f, 0f),
                    FactionPlayer(4_805, GameDefaults.AthensCamp, 46, 1f, 0f), now).Allowed,
                $"{mode}: a MapMode-0 map outside the PvP families is refused (the client shows protected there)");
        }

        // F2: a peace item refuses on the gate itself, so splash and DoT ticks see it too.
        InstallRates((FactionPvpRules.OpenWorldKey, 1m));
        athenian.PeaceUntil = now.AddMinutes(5);
        var peace = registry.EvaluatePlayerPvpAdmission(spartan, athenian, now);
        Check.True(!peace.Allowed && peace.Failure == PvpEligibilityFailure.SafeZone,
            $"{mode}: the target's peace item refuses the gate (F2)");
        athenian.PeaceUntil = default;
        spartan.PeaceUntil = now.AddMinutes(5);
        Check.True(!registry.EvaluatePlayerPvpAdmission(spartan, athenian, now).Allowed,
            $"{mode}: the attacker's peace item refuses the gate (F2)");
        spartan.PeaceUntil = default;
        ArenaFeatureGates.Override = true;
        var ringA = FactionPlayer(4_806, GameDefaults.SpartaCamp, 57, RingX, RingZ);
        var ringB = FactionPlayer(4_807, GameDefaults.SpartaCamp, 57, RingX + 1, RingZ);
        Check.True(registry.EvaluatePlayerPvpAdmission(ringA, ringB, now) is
                { Allowed: true, EntitlementKind: PvpEntitlementKind.MutualDuel },
            $"{mode}: the same faction may fight in the ring");
        ringB.PeaceUntil = now.AddMinutes(5);
        Check.True(!registry.EvaluatePlayerPvpAdmission(ringA, ringB, now).Allowed,
            $"{mode}: a peace item protects in the ring too (F2)");
        ArenaFeatureGates.Override = null;
        ServerRates.ResetToDefaults();
    }

    private static async Task CheckCrossFactionDotAsync(PlayerRuntimeMode mode)
    {
        Check.True(SkillDamageOverTimeCatalog.TryGet(63, out var bleed) && bleed.TickCount >= 3,
            "Bleeding has at least three ticks");
        foreach (var stop in new[] { "peace", "switch-off", "safe-zone", "logout" })
        {
            InstallRates((FactionPvpRules.OpenWorldKey, 1m));
            await using var a = await RuntimePolicySessionSocket.CreateAsync();
            await using var b = await RuntimePolicySessionSocket.CreateAsync();
            var registry = Registry(mode);
            var map = stop == "safe-zone" ? (byte)6 : (byte)7; // Mycenae has a client safe rectangle at (-40, 30)
            var source = FactionPlayer(4_811, GameDefaults.SpartaCamp, map, -40f, 60f);
            var target = FactionPlayer(4_812, GameDefaults.AthensCamp, map, -40f, 61f);
            BindOwned(registry, a.Session, source);
            BindOwned(registry, b.Session, target);
            var now = DateTimeOffset.UtcNow;
            var hpBefore = 0;
            Check.True(registry.TryApplyPlayerSkillDot(b.Session, bleed, source.Id, 4_811_001, now, 3_000),
                $"{mode}/{stop}: cross-faction Bleeding applies");
            await registry.AdvancePlayerRecoveryOnceAsync(now.AddMilliseconds(bleed.IntervalMilliseconds),
                CancellationToken.None);
            Check.True(target.CurrentHp <= 7_000, $"{mode}/{stop}: the first tick lands while admitted");
            switch (stop)
            {
                case "peace": target.PeaceUntil = now.AddMinutes(10); break;
                case "switch-off": InstallRates((FactionPvpRules.OpenWorldKey, 0m)); break;
                case "safe-zone": target.PositionZ = 30f; break; // inside the Mycenae rectangle
                case "logout": registry.Remove(a.Session); break;
            }

            hpBefore = target.CurrentHp;

            await registry.AdvancePlayerRecoveryOnceAsync(now.AddMilliseconds(bleed.IntervalMilliseconds * 2L),
                CancellationToken.None);
            Check.True(target.CurrentHp >= hpBefore, $"{mode}/{stop}: the next tick does nothing");
            target.PeaceUntil = default;
            target.PositionZ = 61f;
            InstallRates((FactionPvpRules.OpenWorldKey, 1m));
            hpBefore = target.CurrentHp;
            await registry.AdvancePlayerRecoveryOnceAsync(now.AddMilliseconds(bleed.IntervalMilliseconds * 3L),
                CancellationToken.None);
            Check.True(target.CurrentHp >= hpBefore, $"{mode}/{stop}: the DoT was dropped, not paused");
        }

        // Same faction on a field map: never admitted, so a DoT put on by any path does nothing.
        {
            InstallRates((FactionPvpRules.OpenWorldKey, 1m));
            await using var a = await RuntimePolicySessionSocket.CreateAsync();
            await using var b = await RuntimePolicySessionSocket.CreateAsync();
            var registry = Registry(mode);
            var source = FactionPlayer(4_813, GameDefaults.SpartaCamp, 7, 0f, 0f);
            var target = FactionPlayer(4_814, GameDefaults.SpartaCamp, 7, 1f, 0f);
            BindOwned(registry, a.Session, source);
            BindOwned(registry, b.Session, target);
            var now = DateTimeOffset.UtcNow;
            registry.TryApplyPlayerSkillDot(b.Session, bleed, source.Id, 4_813_001, now, 3_000);
            for (var tick = 1; tick <= bleed.TickCount; tick++)
            {
                await registry.AdvancePlayerRecoveryOnceAsync(now.AddMilliseconds(bleed.IntervalMilliseconds * (long)tick),
                    CancellationToken.None);
            }

            Check.Equal(10_000, target.CurrentHp, $"{mode}: a same-faction DoT outside the ring does 0 (full HP, no tick)");
        }

        ServerRates.ResetToDefaults();
    }

    private static async Task CheckRingDotAsync(PlayerRuntimeMode mode)
    {
        Check.True(SkillDamageOverTimeCatalog.TryGet(63, out var bleed), "Bleeding definition exists");
        foreach (var leaver in new[] { "source", "target", "ring-off" })
        {
            ServerRates.ResetToDefaults();
            ArenaFeatureGates.Override = null; // the row decides (default on)
            await using var a = await RuntimePolicySessionSocket.CreateAsync();
            await using var b = await RuntimePolicySessionSocket.CreateAsync();
            var registry = Registry(mode);
            var source = FactionPlayer(4_821, GameDefaults.AthensCamp, 57, RingX, RingZ);
            var target = FactionPlayer(4_822, GameDefaults.AthensCamp, 57, RingX + 1, RingZ);
            BindOwned(registry, a.Session, source);
            BindOwned(registry, b.Session, target);
            var now = DateTimeOffset.UtcNow;
            var hpBefore = 0;
            Check.True(registry.TryApplyPlayerSkillDot(b.Session, bleed, source.Id, 4_821_001, now, 3_000),
                $"{mode}: same-faction ring Bleeding applies");
            await registry.AdvancePlayerRecoveryOnceAsync(now.AddMilliseconds(bleed.IntervalMilliseconds),
                CancellationToken.None);
            Check.True(target.CurrentHp <= 7_000, $"{mode}/{leaver}: a ring tick lands while both are in the ring");
            switch (leaver)
            {
                case "source": (source.PositionX, source.PositionZ) = (WaitX, WaitZ); break;
                case "target": (target.PositionX, target.PositionZ) = (WaitX, WaitZ); break;
                case "ring-off": InstallRates((FactionPvpRules.DuelArenaKey, 0m)); break;
            }

            hpBefore = target.CurrentHp;

            await registry.AdvancePlayerRecoveryOnceAsync(now.AddMilliseconds(bleed.IntervalMilliseconds * 2L),
                CancellationToken.None);
            Check.True(target.CurrentHp >= hpBefore, $"{mode}/{leaver}: no tick once the {leaver} left the ring");
            (source.PositionX, source.PositionZ) = (RingX, RingZ);
            (target.PositionX, target.PositionZ) = (RingX + 1, RingZ);
            ServerRates.ResetToDefaults();
            hpBefore = target.CurrentHp;
            await registry.AdvancePlayerRecoveryOnceAsync(now.AddMilliseconds(bleed.IntervalMilliseconds * 3L),
                CancellationToken.None);
            Check.True(target.CurrentHp >= hpBefore, $"{mode}/{leaver}: the ring DoT was dropped, not paused");
        }

        ServerRates.ResetToDefaults();
    }

    private static async Task CheckRingControlsAsync(PlayerRuntimeMode mode)
    {
        var stun = new SkillStatusEffectDefinition(70, 331, 13, 1, false, TimeSpan.FromSeconds(30), TimeSpan.Zero, 0, 0);
        foreach (var leaver in new[] { "none", "source", "target", "logout", "ring-off" })
        {
            ServerRates.ResetToDefaults();
            ArenaFeatureGates.Override = null;
            await using var a = await RuntimePolicySessionSocket.CreateAsync();
            await using var b = await RuntimePolicySessionSocket.CreateAsync();
            var registry = Registry(mode);
            var source = FactionPlayer(4_831, GameDefaults.SpartaCamp, 57, RingX, RingZ);
            var target = FactionPlayer(4_832, GameDefaults.SpartaCamp, 57, RingX + 1, RingZ);
            BindOwned(registry, a.Session, source);
            BindOwned(registry, b.Session, target);
            var now = DateTimeOffset.UtcNow;
            var admission = registry.EvaluatePlayerPvpAdmission(source, target, now);
            Check.True(admission.EntitlementKind == PvpEntitlementKind.MutualDuel,
                $"{mode}: a same-faction ring control is a MutualDuel grant");
            Check.True(await registry.ApplyRuntimeStatusAndPublishAsync(b.Session, stun, now, "fixture-ring-stun",
                CancellationToken.None), $"{mode}/{leaver}: the ring stun applies");
            registry.TrackDuelArenaControl(b.Session, admission, source.Id, stun, now);
            Check.Equal(1, registry.TrackedDuelArenaControlCount, $"{mode}/{leaver}: the ring stun is tracked");
            switch (leaver)
            {
                case "source": (source.PositionX, source.PositionZ) = (WaitX, WaitZ); break;
                case "target": (target.PositionX, target.PositionZ) = (WaitX, WaitZ); break;
                case "logout": registry.Remove(a.Session); break;
                case "ring-off": InstallRates((FactionPvpRules.DuelArenaKey, 0m)); break;
            }

            var later = now.AddSeconds(1);
            await registry.AdvancePlayerRecoveryOnceAsync(later, CancellationToken.None);
            var active = registry.IsRuntimeStatusActive(b.Session, stun.Kind, later);
            if (leaver == "none")
            {
                Check.True(active && registry.TrackedDuelArenaControlCount == 1,
                    $"{mode}: the ring stun stays while both are in the ring");
            }
            else
            {
                Check.True(!active && registry.TrackedDuelArenaControlCount == 0,
                    $"{mode}/{leaver}: the ring stun ends as soon as the {leaver} leaves the ring");
            }
        }

        // A cross-faction control on a field map is not a ring grant and is never tracked.
        {
            InstallRates((FactionPvpRules.OpenWorldKey, 1m));
            await using var a = await RuntimePolicySessionSocket.CreateAsync();
            await using var b = await RuntimePolicySessionSocket.CreateAsync();
            var registry = Registry(mode);
            var source = FactionPlayer(4_833, GameDefaults.SpartaCamp, 7, 0f, 0f);
            var target = FactionPlayer(4_834, GameDefaults.AthensCamp, 7, 1f, 0f);
            BindOwned(registry, a.Session, source);
            BindOwned(registry, b.Session, target);
            var now = DateTimeOffset.UtcNow;
            registry.TrackDuelArenaControl(b.Session, registry.EvaluatePlayerPvpAdmission(source, target, now),
                source.Id, stun, now);
            Check.Equal(0, registry.TrackedDuelArenaControlCount, $"{mode}: a faction-PvP control is not a ring control");
        }

        ServerRates.ResetToDefaults();
    }

    private static int[] SplashCandidateIds(
        GameSessionRegistry registry, ClientSession attacker, ClientSession primary, DateTimeOffset now)
    {
        const System.Reflection.BindingFlags Private =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var sessions = (System.Collections.Concurrent.ConcurrentDictionary<ClientSession, GameSessionContext>)
            typeof(GameSessionRegistry).GetField("_sessions", Private)!.GetValue(registry)!;
        var build = typeof(GameSessionRegistry).GetMethod("BuildPvpElementalCandidatesLocked", Private)
            ?? throw new InvalidOperationException("BuildPvpElementalCandidatesLocked was not found.");
        var result = (System.Collections.IEnumerable)build.Invoke(
            registry, [sessions[attacker], sessions[primary], now])!;
        return result.Cast<object>()
            .Select(static v => ((GameSessionContext)v.GetType().GetProperty("Context")!.GetValue(v)!).CharacterId)
            .ToArray();
    }

    private static void InstallRates(params (string Key, decimal Value)[] values) =>
        ServerRates.Install(ServerRatesSnapshot.Create(
            values.Select(static v => KeyValuePair.Create(v.Key, v.Value)).ToArray(),
            1, DateTimeOffset.UtcNow, "check", "pvp-faction"));

    private static GameCharacter FactionPlayer(int id, byte camp, byte map, float x, float z)
    {
        var character = Player(id, camp);
        character.CurrentMap = map;
        character.PositionX = x;
        character.PositionZ = z;
        character.CheckpointOwnerId = Guid.Parse($"00000000-0000-0000-0000-{id:D12}");
        character.CheckpointOwnerGeneration = 1;
        return character;
    }

    private static void BindOwned(GameSessionRegistry registry, ClientSession session, GameCharacter character)
    {
        var ownership = new PlayerOwnershipFence(character.CheckpointOwnerId, character.CheckpointOwnerGeneration);
        registry.ReplaceAccountSession(character.AccountId, session);
        Check.True(registry.TryBindAccountSessionOwnership(character.AccountId, session, ownership),
            "pvp-faction fixture binds ownership");
        registry.JoinMap(session, character.AccountId, character, WorldObjectIds.ForPlayer(character.Id));
    }
}
