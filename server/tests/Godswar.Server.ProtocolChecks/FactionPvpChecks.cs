using Godswar.Server.Application.Rates;
using Godswar.Server.Application.World;
using Godswar.Server.Game;
using Godswar.Server.Packets;
using Godswar.Server.State;
using Godswar.Server.World.Systems.Combat;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// FACTION-PVP (27 Nov 2026): open-world faction PvP. With pvp.open_world off every frame is byte-identical to the
/// build before; on, open field maps project Peace 1 (enemy-attackable) or 5 (protected here), the arena keeps Team 3,
/// towns and event maps keep the captured 5. The server refuses same camp, safe rectangles and level 30 or below
/// whatever the switch says. Kill Honor: the 2008 formula, capped, diminishing per victim account, daily cap.
/// </summary>
internal static class FactionPvpChecks
{
    public const string CheckName =
        "Faction PvP: field-map PK projection, safe rectangles, level protection, kill Honor ledger";

    private const int SpawnPkOffset = 0x50;
    private const int StatusPkOffset = 232;
    private const uint RemoteObjectId = 7_778;

    public static Task RunAsync()
    {
        try
        {
            CheckRates();
            CheckZones();
            CheckProjection();
            CheckAdmission();
            CheckPvpMaps(); // PVP-MAPS
            CheckLabyrinthOwnCamp(); // LABYRINTH-OWN-CAMP
            CheckHonor();
            CheckKillReputation(); // KILL-REPUTATION (W58)
            CheckDatabaseSafeZones(); // SAFE-ZONES-DB
        }
        finally
        {
            PvpSafeZones.Reset(); // SAFE-ZONES-DB
            ServerRates.ResetToDefaults();
            ArenaFeatureGates.Override = null;
        }
        return Task.CompletedTask;
    }

    private static void Install(decimal openWorld, decimal protectLevel = 30m, decimal cap = 200m,
        decimal battlefields = 0m, decimal cursed = 0m, decimal arrivalRadius = 14m) =>
        ServerRates.Install(ServerRatesSnapshot.Create(
            [
                KeyValuePair.Create(FactionPvpRules.OpenWorldKey, openWorld),
                KeyValuePair.Create(FactionPvpRules.BattlefieldsKey, battlefields), // PVP-MAPS
                KeyValuePair.Create(FactionPvpRules.EventCursedKey, cursed),
                KeyValuePair.Create(FactionPvpRules.ArrivalSafeRadiusKey, arrivalRadius),
                KeyValuePair.Create(FactionPvpRules.ProtectLevelKey, protectLevel),
                KeyValuePair.Create(FactionPvpRules.KillHonorDailyCapKey, cap),
            ],
            1, DateTimeOffset.UtcNow, "check", "test"));

    private static void CheckRates()
    {
        ServerRates.ResetToDefaults();
        Check.True(!FactionPvpRules.OpenWorldEnabled, "open-world PvP is off by default (the release turns it on)");
        Check.Equal(30, FactionPvpRules.ProtectLevel, "level protection defaults to the 2008 server's 30");
        Check.Equal(200, FactionPvpRules.KillHonorDailyCap, "kill Honor daily cap default");
        Check.True(!FactionPvpRules.BattlefieldsEnabled && !FactionPvpRules.EventCursedEnabled,
            "PVP-MAPS: battlefield and Cursed Zone PvP are off by default (the release SQL turns them on)");
        Check.Equal(8, ServerRateCatalog.Definitions.Count(static d => d.Category == FactionPvpRules.Category),
            "eight PvP rates registered (PVP-FACTION added pvp.duel_arena)");
        Check.True(!FactionPvpRules.KillPaysReputation,
            "KILL-REPUTATION: pvp.kill_pays_reputation is off by default (kills pay Honor until the lead turns it on)");
        Check.True(FactionPvpRules.ArrivalSafeRadius == 14m, "PVP-MAPS: arrival safe radius defaults to 14");
    }

    private static void CheckZones()
    {
        foreach (var map in new byte[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 16, 17, 18, 19, 20, 21, 22 })
        {
            Check.True(FactionPvpZones.IsFieldMap(map), $"map {map} is an open field map");
        }
        foreach (var map in new byte[] { 0, 1, 12, 14, 23, 24, 25, 34, 38, 40, 41, 42, 44, 45, 56, 57, 68, 69, 200 })
        {
            Check.True(!FactionPvpZones.IsFieldMap(map), $"map {map} keeps its own rules");
        }

        // Mycenae SafeArea1=-58.8,47.0,-26.4,16.4 (x1,z1,x2,z2): x1 < x < x2, z2 < z < z1, strict like 0x4BD390.
        Check.True(FactionPvpZones.InSafeArea(6, 0, -40f, 30f), "inside the Mycenae rectangle");
        Check.True(FactionPvpZones.InSafeArea(6, 1, -40f, 30f), "attribute 2 protects both camps");
        Check.True(!FactionPvpZones.InSafeArea(6, 0, -40f, 50f), "north of the Mycenae rectangle");
        Check.True(!FactionPvpZones.InSafeArea(6, 0, -58.8f, 30f), "the x1 edge is outside (strict)");
        Check.True(!FactionPvpZones.InSafeArea(6, 0, -40f, 16.4f), "the z2 edge is outside (strict)");
        Check.True(!FactionPvpZones.InSafeArea(13, 0, -40f, 30f), "Peloponnese has no rectangles");
        // Thebes has six rectangles; SafeArea3=-19,153,66,70.
        Check.True(FactionPvpZones.InSafeArea(9, 1, 20f, 100f), "inside Thebes rectangle 3");
        Check.True(!FactionPvpZones.InSafeArea(9, 1, 200f, 100f), "east of every Thebes rectangle");
        // PVP-MAPS: the Pindus bases and Parnassus corners are safe areas now; Lelantine Farm is refused as a whole.
        Check.True(FactionPvpZones.InSafeArea(38, 0, 0f, 177f), "Pindus north base rectangle is a safe area");
        Check.True(FactionPvpZones.InSafeArea(38, 1, 10f, -183f), "the Athenian Pindus arrival is inside the south base");
        Check.True(FactionPvpZones.InSafeArea(68, 0, 215f, -210f), "Parnassus corner rectangle 1 is a safe area");
        Check.True(!FactionPvpZones.InSafeArea(38, 0, 0f, 0f), "mid Pindus is not a safe area");
        Check.True(!FactionPvpZones.InSafeArea(42, 0, 0f, 0f), "Lelantine Farm is not a faction PvP map");
        ServerRates.ResetToDefaults();
        Check.True(FactionPvpZones.IsLevelProtected(Player(4_346, 29, 0f, 0f, 0, 25)),
            "PVP-MAPS: a level 25 player in the Cursed Zone is protected");
        Check.True(!FactionPvpZones.IsLevelProtected(Player(4_348, 42, 0f, 0f, 0, 20)),
            "the level protection is for faction PvP maps only");
        Check.True(FactionPvpZones.IsLevelProtected(Player(4_347, 13, 0f, 0f, 0, 20)),
            "a level 20 player on a field map is protected");
    }

    private static void CheckProjection()
    {
        ArenaFeatureGates.Override = true;
        foreach (var (map, x, z, level, onMode) in new (byte, float, float, int, byte?)[]
                 {
                     (13, 100f, -100f, 120, 1), // Peloponnese field
                     (13, 100f, -100f, 30, 5), // level protection
                     (13, 100f, -100f, 31, 1),
                     (6, -40f, 30f, 120, 5), // Mycenae safe rectangle
                     (6, 0f, 0f, 120, 1),
                     (1, 165f, -97f, 120, null), // Athens: captured 5
                     (38, 0f, 0f, 120, null), // Pindus: pvp.battlefields, not open_world (PVP-MAPS)
                     (68, 0f, 0f, 120, null), // Parnassus: likewise
                     (57, -5f, 32f, 120, 3), // arena: Team mode either way
                 })
        {
            foreach (var camp in new byte[] { GameDefaults.SpartaCamp, GameDefaults.AthensCamp })
            {
                var player = Player(4_343, map, x, z, camp, level);
                var label = $"map {map} ({x},{z}) level {level} camp {camp}";
                Install(0m);
                var spawnOff = PacketBuilder.PlayerWorldSpawn(player, RemoteObjectId);
                var localOff = PacketBuilder.PlayerStatusUpdate(player, ClientStatusAggregate.Empty);
                var remoteOff = PacketBuilder.RemotePlayerStatusUpdate(
                    player, RemoteObjectId, ClientStatusAggregate.Empty, pkMode: null);
                Install(1m);
                var spawnOn = PacketBuilder.PlayerWorldSpawn(player, RemoteObjectId);
                var localOn = PacketBuilder.PlayerStatusUpdate(player, ClientStatusAggregate.Empty);
                var remoteOn = PacketBuilder.RemotePlayerStatusUpdate(
                    player, RemoteObjectId, ClientStatusAggregate.Empty, pkMode: null);
                var dummyOn = PacketBuilder.RemotePlayerStatusUpdate(
                    player, RemoteObjectId, ClientStatusAggregate.Empty, pkMode: 1);

                var offMode = map == 57 ? DuelArenaPkMode.TeamMode : (byte)5;
                Check.Equal(offMode, spawnOff[SpawnPkOffset], $"{label}: switch off keeps the old spawn byte");
                Check.Equal(offMode, localOff[StatusPkOffset], $"{label}: switch off keeps the old local byte");
                Check.Equal(offMode, remoteOff[StatusPkOffset], $"{label}: switch off keeps the old remote byte");
                Check.Equal((byte)1, dummyOn[StatusPkOffset], $"{label}: an explicit training-dummy mode 1 still wins");
                var expected = onMode ?? 5;
                Check.Equal(expected, spawnOn[SpawnPkOffset], $"{label}: spawn byte with the switch on");
                Check.Equal(expected, localOn[StatusPkOffset], $"{label}: local status byte with the switch on");
                Check.Equal(expected, remoteOn[StatusPkOffset], $"{label}: remote status byte with the switch on");
                Check.True(OnlyByteDiffers(spawnOff, spawnOn, SpawnPkOffset) &&
                           OnlyByteDiffers(localOff, localOn, StatusPkOffset) &&
                           OnlyByteDiffers(remoteOff, remoteOn, StatusPkOffset),
                    $"{label}: the switch changes nothing but the PK byte");
            }
        }

        Install(1m);
        var peaceful = Player(4_344, 13, 0f, 0f, GameDefaults.SpartaCamp, 120);
        peaceful.PeaceUntil = DateTimeOffset.UtcNow.AddMinutes(5);
        Check.True(PlayerPkModeProjection.For(peaceful) == 5, "a peace item shows as protected");
        Install(1m, protectLevel: 0m);
        Check.True(PlayerPkModeProjection.For(Player(4_345, 13, 0f, 0f, 0, 5)) == 1,
            "protection level 0 = a level 5 player is attackable");
        Check.True(PlayerPkModeProjection.For(null) is null, "no character, no projection");
    }

    private static void CheckAdmission()
    {
        var content = GameplayContentCatalog.Empty with
        {
            Maps =
            [
                new GameplayMapDefinition(1, "Athens", "Athens", 0, 5),
                new GameplayMapDefinition(6, "Mycenae_All", "Mycenae", 150, 0),
                new GameplayMapDefinition(13, "Peloponnese_All", "Peloponnese", 52, 0),
            ]
        };
        var catalog = PvpWorldAuthorityCatalog.Create(content);
        var now = DateTimeOffset.UtcNow;
        foreach (var openWorld in new[] { 0m, 1m })
        {
            Install(openWorld);
            var label = $"open_world={openWorld}";
            var spartan = Player(500, 13, 10f, 10f, GameDefaults.SpartaCamp, 120);
            var athenian = Player(501, 13, 12f, 10f, GameDefaults.AthensCamp, 120);
            var result = catalog.EvaluateOpposingFaction(spartan, athenian, now);
            Check.True(openWorld == 1m
                    ? result.Allowed && result.EntitlementKind == PvpEntitlementKind.OpposingFaction
                    : !result.Allowed && result.Failure == PvpEligibilityFailure.SafeZone, // PVP-FACTION (K, F1)
                $"{label}: opposite factions on a field map are admitted only with pvp.open_world on");
            Check.True(!catalog.EvaluateOpposingFaction(
                    spartan, Player(502, 13, 12f, 10f, GameDefaults.SpartaCamp, 120), now).Allowed,
                $"{label}: same faction is refused outside the arena");
            Check.True(!catalog.EvaluateOpposingFaction(
                    spartan, Player(503, 13, 12f, 10f, GameDefaults.AthensCamp, 30), now).Allowed,
                $"{label}: a level 30 target is protected");
            Check.True(!catalog.EvaluateOpposingFaction(
                    Player(504, 13, 10f, 10f, GameDefaults.SpartaCamp, 25), athenian, now).Allowed,
                $"{label}: a level 25 attacker cannot attack");
            var inRect = Player(505, 6, -40f, 30f, GameDefaults.AthensCamp, 120);
            var outRect = Player(506, 6, -40f, 60f, GameDefaults.SpartaCamp, 120);
            var rect = catalog.EvaluateOpposingFaction(outRect, inRect, now);
            Check.True(!rect.Allowed && rect.Failure == PvpEligibilityFailure.SafeZone,
                $"{label}: a target in the Mycenae safe rectangle is refused");
            Check.True(!catalog.EvaluateOpposingFaction(inRect, outRect, now).Allowed,
                $"{label}: an attacker in the safe rectangle is refused");
            Check.True(catalog.EvaluateOpposingFaction(
                    outRect, Player(507, 6, -40f, 70f, GameDefaults.AthensCamp, 120), now).Allowed == (openWorld == 1m), // PVP-FACTION (K, F1): refused with the switch off
                $"{label}: both outside the Mycenae rectangle are admitted");
            Check.True(!catalog.EvaluateOpposingFaction(
                    Player(508, 1, 0f, 0f, GameDefaults.SpartaCamp, 120),
                    Player(509, 1, 1f, 0f, GameDefaults.AthensCamp, 120), now).Allowed,
                $"{label}: nobody can attack in a town (map mode 5)");
        }
    }

    /// <summary>
    /// PVP-MAPS (28 Nov): pvp.battlefields (34, 38, 44, 68) and pvp.event_cursed (24, 28, 29) project Peace 1 / 5 like
    /// the field maps; each switch off keeps the frames byte-identical; Lelantine Farm 42 never changes and is refused.
    /// </summary>
    private static void CheckPvpMaps()
    {
        ArenaFeatureGates.Override = true;
        foreach (var (map, x, z, level, onMode, battle) in new (byte, float, float, int, byte, bool)[]
                 {
                     (34, 180f, -120f, 80, 1, true), // Ni Mini Valley
                     (38, 0f, 0f, 120, 1, true), // mid Pindus
                     (38, 14f, 180f, 120, 5, true), // the Spartan Pindus arrival (north base rectangle)
                     (38, 10f, -183f, 120, 5, true), // the Athenian Pindus arrival (south base rectangle)
                     (44, 137f, -159f, 80, 5, true), // Troy beach arrival: arrival circle
                     (44, 137f, -130f, 80, 1, true), // Troy beach, 29 units up
                     (68, 0f, 0f, 80, 1, true), // mid Parnassus
                     (68, 215f, -210f, 80, 5, true), // Parnassus corner rectangle
                     (29, -196f, 44f, 80, 5, false), // Cursed Zone shared arrival: arrival circle
                     (29, -196f, 59f, 80, 1, false), // 15 units out: just outside the circle
                     (34, 216f, -210f, 80, 5, true), // Ni Mini Spartan arrival circle
                     (29, -196f, 44f, 25, 5, false), // Cursed Zone Lv25: protected
                     (24, 0f, 0f, 80, 1, false),
                     (28, 0f, 0f, 80, 1, false),
                 })
        {
            foreach (var camp in new byte[] { GameDefaults.SpartaCamp, GameDefaults.AthensCamp })
            {
                var player = Player(4_360, map, x, z, camp, level);
                var label = $"PVP-MAPS map {map} ({x},{z}) level {level} camp {camp}";
                Install(1m); // open_world on alone changes nothing here
                var spawnOff = PacketBuilder.PlayerWorldSpawn(player, RemoteObjectId);
                var localOff = PacketBuilder.PlayerStatusUpdate(player, ClientStatusAggregate.Empty);
                var remoteOff = PacketBuilder.RemotePlayerStatusUpdate(
                    player, RemoteObjectId, ClientStatusAggregate.Empty, pkMode: null);
                // The other family's switch alone changes nothing either.
                Install(1m, battlefields: battle ? 0m : 1m, cursed: battle ? 1m : 0m);
                var spawnOther = PacketBuilder.PlayerWorldSpawn(player, RemoteObjectId);
                Install(1m, battlefields: battle ? 1m : 0m, cursed: battle ? 0m : 1m);
                var spawnOn = PacketBuilder.PlayerWorldSpawn(player, RemoteObjectId);
                var localOn = PacketBuilder.PlayerStatusUpdate(player, ClientStatusAggregate.Empty);
                var remoteOn = PacketBuilder.RemotePlayerStatusUpdate(
                    player, RemoteObjectId, ClientStatusAggregate.Empty, pkMode: null);
                Check.Equal((byte)5, spawnOff[SpawnPkOffset], $"{label}: switch off keeps the captured spawn byte");
                Check.Equal((byte)5, localOff[StatusPkOffset], $"{label}: switch off keeps the captured local byte");
                Check.Equal((byte)5, remoteOff[StatusPkOffset], $"{label}: switch off keeps the captured remote byte");
                Check.True(spawnOther.AsSpan().SequenceEqual(spawnOff), $"{label}: the other switch changes nothing");
                Check.Equal(onMode, spawnOn[SpawnPkOffset], $"{label}: spawn byte with its switch on");
                Check.Equal(onMode, localOn[StatusPkOffset], $"{label}: local status byte with its switch on");
                Check.Equal(onMode, remoteOn[StatusPkOffset], $"{label}: remote status byte with its switch on");
                Check.True(OnlyByteDiffers(spawnOff, spawnOn, SpawnPkOffset) &&
                           OnlyByteDiffers(localOff, localOn, StatusPkOffset) &&
                           OnlyByteDiffers(remoteOff, remoteOn, StatusPkOffset),
                    $"{label}: the switch changes nothing but the PK byte");
            }
        }

        // PVP-MAPS pv2c: kill Honor follows the same per-family switch (GameClientHandler.FactionPvp.cs).
        Install(0m, battlefields: 1m, cursed: 0m);
        Check.True(FactionPvpZones.IsFactionPvpOn(44) && FactionPvpZones.IsFactionPvpOn(34) &&
                   !FactionPvpZones.IsFactionPvpOn(29) && !FactionPvpZones.IsFactionPvpOn(13) &&
                   !FactionPvpZones.IsFactionPvpOn(42),
            "PVP-MAPS: Honor maps follow their own switch (Troy/Ni Mini on; Cursed, field, Lelantine off)");
        Install(0m, battlefields: 0m, cursed: 1m);
        Check.True(FactionPvpZones.IsFactionPvpOn(29) && FactionPvpZones.IsFactionPvpOn(24) &&
                   !FactionPvpZones.IsFactionPvpOn(68),
            "PVP-MAPS: the Cursed Zone pays only with pvp.event_cursed");
        Install(0m, battlefields: 1m, cursed: 1m);
        Check.True(PlayerPkModeProjection.For(Player(4_371, 13, 100f, -100f, 0, 120)) is null,
            "PVP-MAPS: a field map follows pvp.open_world only (off while the other two are on)");
        Install(1m, battlefields: 1m, cursed: 1m);
        foreach (var (map, x, z) in new (byte, float, float)[] { (42, 0f, 0f), (42, 300f, 300f), (1, 165f, -97f), (32, 0f, 0f) })
        {
            Check.True(PlayerPkModeProjection.For(Player(4_370, map, x, z, 0, 120)) is null,
                $"PVP-MAPS: map {map} keeps the captured byte with every switch on");
        }

        var content = GameplayContentCatalog.Empty with
        {
            Maps =
            [
                new GameplayMapDefinition(29, "Execratively3", "Cursed Zone", 0, 0),
                new GameplayMapDefinition(38, "Pindus", "Pindus", 0, 0),
                new GameplayMapDefinition(42, "Lelantine", "Lelantine Farm", 0, 0),
                new GameplayMapDefinition(24, "Execratively1", "Cursed Zone", 0, 0),
                new GameplayMapDefinition(28, "Execratively2", "Cursed Zone", 0, 0),
                new GameplayMapDefinition(34, "NiMini", "Ni Mini Valley", 0, 0),
                new GameplayMapDefinition(44, "Troy", "Troy", 0, 0),
                new GameplayMapDefinition(68, "Parnassus", "Parnassus", 0, 0),
            ]
        };
        var catalog = PvpWorldAuthorityCatalog.Create(content);
        var now = DateTimeOffset.UtcNow;
        foreach (var on in new[] { 0m, 1m })
        {
            Install(1m, battlefields: on, cursed: on);
            var label = $"PVP-MAPS switches={on}";
            var spartan = Player(600, 38, 0f, 0f, GameDefaults.SpartaCamp, 120);
            Check.True(catalog.EvaluateOpposingFaction(spartan, Player(601, 38, 2f, 0f, GameDefaults.AthensCamp, 120), now).Allowed == (on == 1m), // PVP-FACTION (K, F1): refused with the switch off
                $"{label}: opposite factions mid Pindus are admitted (as before)");
            Check.True(!catalog.EvaluateOpposingFaction(spartan, Player(602, 38, 2f, 0f, GameDefaults.SpartaCamp, 120), now).Allowed,
                $"{label}: same faction on Pindus is refused");
            var based = catalog.EvaluateOpposingFaction(spartan, Player(603, 38, 10f, -183f, GameDefaults.AthensCamp, 120), now);
            Check.True(!based.Allowed && based.Failure == PvpEligibilityFailure.SafeZone,
                $"{label}: a target in a Pindus base is refused");
            Check.True(!catalog.EvaluateOpposingFaction(
                    Player(604, 42, 0f, 0f, GameDefaults.SpartaCamp, 120),
                    Player(605, 42, 2f, 0f, GameDefaults.AthensCamp, 120), now).Allowed,
                $"{label}: Lelantine Farm is peaceful");
            Check.True(catalog.EvaluateOpposingFaction(
                    Player(606, 29, 0f, 0f, GameDefaults.SpartaCamp, 80),
                    Player(607, 29, 2f, 0f, GameDefaults.AthensCamp, 80), now).Allowed == (on == 1m), // PVP-FACTION (K, F1): refused with the switch off
                $"{label}: opposite factions in the Cursed Zone are admitted");
            Check.True(!catalog.EvaluateOpposingFaction(
                    Player(608, 29, 0f, 0f, GameDefaults.SpartaCamp, 80),
                    Player(609, 29, 2f, 0f, GameDefaults.AthensCamp, 25), now).Allowed,
                $"{label}: a level 25 target in the Cursed Zone is protected");
            var inCircle = catalog.EvaluateOpposingFaction(
                Player(614, 29, -180f, 44f, GameDefaults.SpartaCamp, 80),
                Player(615, 29, -196f, 50f, GameDefaults.AthensCamp, 80), now);
            Check.True(!inCircle.Allowed && inCircle.Failure == PvpEligibilityFailure.SafeZone,
                $"{label}: a target inside the Cursed Zone arrival circle is refused");
            Check.True(catalog.EvaluateOpposingFaction(
                    Player(616, 29, -180f, 59f, GameDefaults.SpartaCamp, 80),
                    Player(617, 29, -196f, 59f, GameDefaults.AthensCamp, 80), now).Allowed == (on == 1m), // PVP-FACTION (K, F1): refused with the switch off
                $"{label}: both just outside the arrival circle are admitted");
            Install(1m, battlefields: on, cursed: on, arrivalRadius: 0m);
            Check.True(catalog.EvaluateOpposingFaction(
                    Player(618, 29, -180f, 44f, GameDefaults.SpartaCamp, 80),
                    Player(619, 29, -196f, 44f, GameDefaults.AthensCamp, 80), now).Allowed == (on == 1m), // PVP-FACTION (K, F1): refused with the switch off
                $"{label}: radius 0 turns the arrival circles off");
            Check.True(!catalog.EvaluateOpposingFaction(
                    Player(620, 38, 0f, 0f, GameDefaults.SpartaCamp, 120),
                    Player(621, 38, 10f, -183f, GameDefaults.AthensCamp, 120), now).Allowed,
                $"{label}: radius 0 leaves the Pindus base rectangles");
            Install(1m, battlefields: on, cursed: on);
            foreach (var map in new byte[] { 24, 28, 34, 44, 68 })
            {
                Check.True(catalog.EvaluateOpposingFaction(
                        Player(610, map, 0f, 0f, GameDefaults.SpartaCamp, 120),
                        Player(611, map, 2f, 0f, GameDefaults.AthensCamp, 120), now).Allowed == (on == 1m), // PVP-FACTION (K, F1)
                    $"{label}: opposite factions on map {map} are admitted only with its switch on");
                Check.True(!catalog.EvaluateOpposingFaction(
                        Player(612, map, 0f, 0f, GameDefaults.SpartaCamp, 120),
                        Player(613, map, 2f, 0f, GameDefaults.SpartaCamp, 120), now).Allowed,
                    $"{label}: same faction on map {map} is refused");
            }
        }
    }

    /// <summary>LABYRINTH-OWN-CAMP: Cyclades 30 is Athens', Dodecanese 31 Sparta's; the rate (default 1) turns it off.</summary>
    private static void CheckLabyrinthOwnCamp()
    {
        ServerRates.ResetToDefaults();
        Check.True(HeraLabyrinthOwnCamp.Enabled, "event.labyrinth_own_camp is on by default");
        var spartan = Player(700, 0, 0f, 0f, GameDefaults.SpartaCamp, 80);
        var athenian = Player(701, 1, 0f, 0f, GameDefaults.AthensCamp, 80);
        Check.True(HeraLabyrinthOwnCamp.IsWrongCamp(athenian, 31), "an Athenian may not enter the Dodecanese");
        Check.True(!HeraLabyrinthOwnCamp.IsWrongCamp(spartan, 31), "a Spartan enters the Dodecanese");
        Check.True(HeraLabyrinthOwnCamp.IsWrongCamp(spartan, 30), "a Spartan may not enter the Cyclades");
        Check.True(!HeraLabyrinthOwnCamp.IsWrongCamp(athenian, 30), "an Athenian enters the Cyclades");
        Check.True(!HeraLabyrinthOwnCamp.IsWrongCamp(athenian, 32), "other maps are not checked");
        ServerRates.Install(ServerRatesSnapshot.Create(
            [KeyValuePair.Create(HeraLabyrinthOwnCamp.Key, 0m)], 1, DateTimeOffset.UtcNow, "check", "test"));
        Check.True(!HeraLabyrinthOwnCamp.IsWrongCamp(athenian, 31), "switch 0: anyone enters, as before");
        ServerRates.ResetToDefaults();
    }

    private static void CheckHonor()
    {
        Check.Equal(20, FactionKillHonorLedger.BaseHonor(100, 100), "same level pays 20 (2008 formula)");
        Check.Equal(10, FactionKillHonorLedger.BaseHonor(110, 100), "10 levels above pays 10");
        Check.Equal(0, FactionKillHonorLedger.BaseHonor(125, 100), "20+ levels above pays nothing");
        Check.Equal(30, FactionKillHonorLedger.BaseHonor(60, 100), "the top end is capped at 30");

        var ledger = new FactionKillHonorLedger();
        var t = DateTimeOffset.Parse("2026-11-27T01:00:00Z");
        Check.Equal(20, ledger.Record(1, 2, 100, 100, 200, t).Honor, "first kill of a victim account: full");
        Check.Equal(10, ledger.Record(1, 2, 100, 100, 200, t.AddMinutes(1)).Honor, "second within 24 h: half");
        Check.Equal(0, ledger.Record(1, 2, 100, 100, 200, t.AddMinutes(2)).Honor, "third within 24 h: nothing");
        Check.Equal(20, ledger.Record(1, 3, 100, 100, 200, t.AddMinutes(3)).Honor, "another victim account pays");
        Check.Equal(20, ledger.Record(1, 2, 100, 100, 200, t.AddHours(25)).Honor, "24 h later the pair pays again");
        Check.Equal(0, ledger.Record(4, 4, 100, 100, 200, t).Honor, "same account pays nothing");
        // MULTILOGIN-POLICY ml4: with account.multi_login = 1 a same-account pair is a pair like any other.
        var shared = new FactionKillHonorLedger();
        Check.Equal(20, shared.Record(8, 8, 100, 100, 200, t, sameAccountCounts: true).Honor, "ml4: same account, switch 1: full");
        Check.Equal(10, shared.Record(8, 8, 100, 100, 200, t.AddMinutes(1), sameAccountCounts: true).Honor, "ml4: second within 24 h: half");
        Check.Equal(0, shared.Record(8, 8, 100, 100, 200, t.AddMinutes(2), sameAccountCounts: true).Honor, "ml4: third within 24 h: nothing");
        Check.Equal(0, ledger.Record(5, 6, 100, 100, 0, t).Honor, "cap 0 = Honor off");

        var capped = new FactionKillHonorLedger();
        var total = 0;
        for (var victim = 100; victim < 120; victim++)
        {
            total += capped.Record(9, victim, 100, 100, 50, t).Honor;
        }
        Check.Equal(50, total, "the daily cap stops a killer account at the cap");
        Check.Equal(20, capped.Record(9, 200, 100, 100, 50, t.AddDays(1)).Honor, "a new UTC day pays again");
    }

    /// <summary>
    /// KILL-REPUTATION (W58): the Reputation row (GameData+0x294) is PlayerDetail wire 60 and the local 10166 wire 64;
    /// the killer's 10027 carries his own id at wire 108 and the gain at wire 112 (client RE 30 Nov 2026).
    /// </summary>
    private static void CheckKillReputation()
    {
        var character = Player(41, 44, 137f, -130f, GameDefaults.SpartaCamp, 120);
        var zero = PacketBuilder.PlayerDetail(character);
        Check.Equal(0, BitConverter.ToInt32(zero, 60), "PlayerDetail wire 60 is 0 for a character without Reputation");
        character.Reputation = 1234;
        character.MedusaHonorPoints = 77;
        var detail = PacketBuilder.PlayerDetail(character);
        Check.Equal(1234, BitConverter.ToInt32(detail, 60), "PlayerDetail wire 60 carries the Reputation total");
        Check.Equal(77, BitConverter.ToInt32(detail, 124), "PlayerDetail wire 124 still carries Honor");
        Check.True(detail.Length == zero.Length &&
                   detail.AsSpan(0, 60).SequenceEqual(zero.AsSpan(0, 60)) &&
                   detail.AsSpan(64, 60).SequenceEqual(zero.AsSpan(64, 60)) &&
                   detail.AsSpan(128).SequenceEqual(zero.AsSpan(128)),
            "PlayerDetail: only the Reputation and Honor fields moved");

        var local = PacketBuilder.PlayerStatusUpdate(character, 0x1448);
        Check.Equal(1234, BitConverter.ToInt32(local, 64), "local 10166 wire 64 carries the Reputation total");
        var remote = PacketBuilder.PlayerStatusUpdate(character, RemoteObjectId);
        Check.Equal(0, BitConverter.ToInt32(remote, 64), "remote 10166 keeps wire 64 at the template 0");

        var plain = PacketBuilder.WonderlandPlayerDeath(16);
        Check.True(PacketBuilder.WonderlandPlayerDeath(16, 0x1448, 0).SequenceEqual(plain),
            "a zero gain leaves the 10027 byte-identical (killer -1, gain 0)");
        var line = PacketBuilder.WonderlandPlayerDeath(16, 0x1448, 20);
        Check.Equal(116, line.Length, "killer's 10027 keeps 116 bytes");
        Check.Equal(0x1448, BitConverter.ToInt32(line, 108), "killer's 10027 wire 108 = his own object id");
        Check.Equal(20, BitConverter.ToInt32(line, 112), "killer's 10027 wire 112 = the gain");
        Check.True(line.AsSpan(0, 108).SequenceEqual(plain.AsSpan(0, 108)),
            "killer's 10027: slots stay -1 and nothing else moves (no reward-slot path)");

        var award = new FactionKillLineAward(20);
        Check.True(award.TryTake() && !award.TryTake(), "a kill-line offer is taken once");
        Check.True(award.WasTakenByPublisher && !award.WasSent, "taken, not yet sent");
        award.Complete(sent: true);
        Check.True(award.WasSent, "sent after the 10027 went out");
        var failed = new FactionKillLineAward(5);
        failed.TryTake();
        failed.Complete(sent: false);
        Check.True(!failed.WasSent && !failed.WasTakenByPublisher, "a failed send falls back to the text line");
        var withdrawn = new FactionKillLineAward(3);
        Check.True(withdrawn.TryWithdraw() && !withdrawn.TryTake() && withdrawn.Completion.IsCompleted,
            "an offer the killer's loop withdrew can no longer be taken by a publisher (no double line)");
        var racing = new FactionKillLineAward(3);
        Check.True(racing.TryTake() && !racing.TryWithdraw() && !racing.Completion.IsCompleted,
            "an offer a publisher took cannot be withdrawn; the loop waits for its send");

        Check.Equal("kill rewards off", FactionKillReputationAward.PlayerReason("honor off"),
            "a 0 daily cap reads 'kill rewards off' on the Reputation line, not 'honor off'");
        Check.Equal("full", FactionKillReputationAward.PlayerReason("full"), "other ledger reasons are kept");
        Install(openWorld: 0m, battlefields: 1m);
        Check.True(!FactionPvpRules.KillPaysReputation, "switch 0 (absent row) pays Honor");
        ServerRates.Install(ServerRatesSnapshot.Create(
            [KeyValuePair.Create(FactionPvpRules.KillPaysReputationKey, 1m)], 2, DateTimeOffset.UtcNow, "check", "test"));
        Check.True(FactionPvpRules.KillPaysReputation, "switch 1 pays Reputation");
        ServerRates.ResetToDefaults();
    }

    private static bool OnlyByteDiffers(byte[] before, byte[] after, int offset)
    {
        if (before.Length != after.Length)
        {
            return false;
        }
        for (var index = 0; index < before.Length; index++)
        {
            if (index != offset && before[index] != after[index])
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// SAFE-ZONES-DB (the admin 8 Dec 2026, request L): the migration seeds exactly the compiled rectangles and arrival
    /// points; a database snapshot replaces them (a new zone protects, a switched-off one does not, a point's own radius
    /// wins); a missing or empty table keeps the compiled values.
    /// </summary>
    private static void CheckDatabaseSafeZones()
    {
        var sql = PostgresSchemaMigrationCatalog.All.Single(m => m.Id == "20261208_266_pvp_safe_zones").Sql;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var rectRows = System.Text.RegularExpressions.Regex.Matches(sql,
                @"\((\d+), (\d+), (-?[\d.]+), (-?[\d.]+), (-?[\d.]+), (-?[\d.]+), (\d+), 'client safe area'\)")
            .Select(m => (Map: short.Parse(m.Groups[1].Value, inv), Index: short.Parse(m.Groups[2].Value, inv),
                X1: float.Parse(m.Groups[3].Value, inv), Z1: float.Parse(m.Groups[4].Value, inv),
                X2: float.Parse(m.Groups[5].Value, inv), Z2: float.Parse(m.Groups[6].Value, inv),
                Attribute: short.Parse(m.Groups[7].Value, inv)))
            .ToList();
        var seeds = MapTemplateSeeds.SafeAreas.Select(a => (Map: a.MapId, Index: a.AreaIndex, a.X1, a.Z1, a.X2, a.Z2,
            Attribute: a.Attribute ?? (short)-1)).ToList();
        Check.Equal(seeds.Count, rectRows.Count, "SAFE-ZONES-DB: the migration seeds every compiled rectangle");
        Check.True(seeds.SequenceEqual(rectRows), "SAFE-ZONES-DB: seeded rectangles equal the compiled ones exactly");
        var pointRows = System.Text.RegularExpressions.Regex.Matches(sql, @"\((\d+), (\d+), (-?[\d.]+), (-?[\d.]+), '[^']*arrival[^']*'\)|\((\d+), (\d+), (-?[\d.]+), (-?[\d.]+), '[^']*hop landing'\)")
            .Select(m => m.Groups[1].Success
                ? (Map: short.Parse(m.Groups[1].Value, inv), X: float.Parse(m.Groups[3].Value, inv), Z: float.Parse(m.Groups[4].Value, inv))
                : (Map: short.Parse(m.Groups[5].Value, inv), X: float.Parse(m.Groups[7].Value, inv), Z: float.Parse(m.Groups[8].Value, inv)))
            .OrderBy(p => p.Map).ThenBy(p => p.X).ThenBy(p => p.Z).ToList();
        var compiledPoints = FactionPvpZones.ArrivalPoints.SelectMany(p => p.Value.Select(v => (Map: p.Key, v.X, v.Z)))
            .OrderBy(p => p.Map).ThenBy(p => p.X).ThenBy(p => p.Z).ToList();
        Check.Equal(compiledPoints.Count, pointRows.Count, "SAFE-ZONES-DB: the migration seeds every compiled arrival point");
        Check.True(compiledPoints.SequenceEqual(pointRows), "SAFE-ZONES-DB: seeded arrival points equal the compiled ones exactly");

        PvpSafeZones.Reset();
        Check.Equal("compiled", PvpSafeZones.Current.RectSource, "SAFE-ZONES-DB: compiled until the database is read");
        Check.Equal(16, PvpSafeZones.Current.RectCount, "SAFE-ZONES-DB: 16 compiled rectangles");
        Check.Equal(11, PvpSafeZones.Current.PointCount, "SAFE-ZONES-DB: 11 compiled arrival points");

        // The database's rows replace the compiled ones: a new zone on Peloponnese (no client rectangle), Mycenae's
        // rectangle switched off, a Sparta-only zone, and a Troy point with its own radius.
        PvpSafeZones.Install(PvpSafeZoneSnapshot.From(
            [
                (13, 1, new PvpSafeRect(90f, -90f, 110f, -110f, 2), true),
                (6, 1, new PvpSafeRect(-58.8f, 47f, -26.4f, 16.4f, 2), false),
                (9, 1, new PvpSafeRect(0f, 20f, 20f, 0f, GameDefaults.SpartaCamp), true),
                (8, 1, new PvpSafeRect(10f, 0f, 0f, 10f, 2), true), // wrong orientation: skipped
            ],
            [(44, 1, new PvpArrivalPoint(137f, -159f, 3m), true)]));
        Check.Equal("database", PvpSafeZones.Current.RectSource, "SAFE-ZONES-DB: database rectangles installed");
        Check.True(FactionPvpZones.InSafeArea(13, 0, 100f, -100f), "SAFE-ZONES-DB: a database zone on Peloponnese protects");
        Check.True(!FactionPvpZones.InSafeArea(13, 0, 120f, -100f), "SAFE-ZONES-DB: outside the database zone is open");
        Check.True(!FactionPvpZones.InSafeArea(6, 0, -40f, 30f), "SAFE-ZONES-DB: a switched-off rectangle protects nobody");
        Check.True(FactionPvpZones.InSafeArea(9, GameDefaults.SpartaCamp, 10f, 10f), "SAFE-ZONES-DB: Sparta-only zone protects Sparta");
        Check.True(!FactionPvpZones.InSafeArea(9, GameDefaults.AthensCamp, 10f, 10f), "SAFE-ZONES-DB: ... and not Athens");
        Check.True(!FactionPvpZones.InSafeArea(8, 0, 5f, 5f), "SAFE-ZONES-DB: a rectangle with x1 > x2 is skipped");
        Check.True(FactionPvpZones.InArrivalCircle(14m, 44, 139f, -159f), "SAFE-ZONES-DB: inside a point's own radius 3");
        Check.True(!FactionPvpZones.InArrivalCircle(14m, 44, 145f, -159f), "SAFE-ZONES-DB: a point's own radius beats the rate");
        Check.True(!FactionPvpZones.InArrivalCircle(14m, 34, 216f, -220f), "SAFE-ZONES-DB: database points replace compiled ones");
        Install(1m);
        Check.True(PlayerPkModeProjection.For(Player(4_380, 13, 100f, -100f, 0, 120)) == 5,
            "SAFE-ZONES-DB: a player in a database zone shows as protected");
        Check.True(PlayerPkModeProjection.For(Player(4_381, 13, 130f, -100f, 0, 120)) == 1,
            "SAFE-ZONES-DB: a player outside it shows as attackable");
        var content = GameplayContentCatalog.Empty with
        {
            Maps = [new GameplayMapDefinition(13, "Peloponnese_All", "Peloponnese", 52, 0)]
        };
        var catalog = PvpWorldAuthorityCatalog.Create(content);
        var now = DateTimeOffset.UtcNow;
        var attacker = Player(4_382, 13, 130f, -100f, GameDefaults.SpartaCamp, 120);
        var inside = catalog.EvaluateOpposingFaction(attacker, Player(4_383, 13, 100f, -100f, GameDefaults.AthensCamp, 120), now);
        Check.True(!inside.Allowed && inside.Failure == PvpEligibilityFailure.SafeZone,
            "SAFE-ZONES-DB: the server refuses an attack on a player in a database zone");
        Check.True(catalog.EvaluateOpposingFaction(attacker, Player(4_384, 13, 125f, -100f, GameDefaults.AthensCamp, 120), now).Allowed,
            "SAFE-ZONES-DB: and admits it outside");

        // An empty or missing table (null) keeps the compiled values of that table.
        PvpSafeZones.Install(PvpSafeZoneSnapshot.From(null, null));
        Check.True(FactionPvpZones.InSafeArea(6, 0, -40f, 30f) && !FactionPvpZones.InSafeArea(13, 0, 100f, -100f),
            "SAFE-ZONES-DB: no rows = the compiled rectangles");
        Check.True(FactionPvpZones.InArrivalCircle(14m, 34, 216f, -220f), "SAFE-ZONES-DB: no rows = the compiled points");
        PvpSafeZones.Reset();
        ServerRates.ResetToDefaults();
    }

    private static GameCharacter Player(int id, byte map, float x, float z, byte camp, int level) =>
        new()
        {
            Id = id,
            AccountId = id,
            Name = $"Faction{id}",
            CurrentMap = map,
            PositionX = x,
            PositionZ = z,
            Camp = camp,
            Level = level,
            CurrentHp = 10_000,
            MaxHp = 10_000,
            CurrentMp = 500,
            MaxMp = 500
        };
}
