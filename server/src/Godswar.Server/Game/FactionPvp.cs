using System.Collections.Concurrent;
using System.Collections.Frozen;
using Godswar.Server.Application.Rates;
using Godswar.Server.State;

namespace Godswar.Server.Game;

// FACTION-PVP (the admin 27 Nov 2026): "Opposite factions should be able to PvP outside of safe zones, but same factions can
// only hurt one another in the designated duel arena." Causes and the map list: docs/evidence/faction-pvp/CAUSES.md.

/// <summary>FACTION-PVP: the hot rates (category "PvP"; PVP-MAPS added pvp.battlefields and pvp.event_cursed).</summary>
internal static class FactionPvpRules
{
    public const string Category = "PvP";
    public const string OpenWorldKey = "pvp.open_world";
    public const string ProtectLevelKey = "pvp.protect_level";
    public const string KillHonorDailyCapKey = "pvp.kill_honor_daily_cap";
    public const string BattlefieldsKey = "pvp.battlefields"; // PVP-MAPS pv2 (the admin 28 Nov)
    public const string EventCursedKey = "pvp.event_cursed"; // PVP-MAPS pv3 part A (the admin 28 Nov)
    public const string ArrivalSafeRadiusKey = "pvp.arrival_safe_radius"; // PVP-MAPS (lead 28 Nov): arrival circles
    public const string KillPaysReputationKey = "pvp.kill_pays_reputation"; // KILL-REPUTATION (W58, the admin pv2d o2)
    public const string DuelArenaKey = "pvp.duel_arena"; // PVP-FACTION (K, 8 Dec 2026): the ring, hot

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(OpenWorldKey, Category, "Open-world faction PvP", "0/1",
            ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 10,
            "Packets/PacketBuilder.PlayerWorld.cs, PacketBuilder.PlayerStatusUpdate.cs, Game/FactionPvp.cs",
            "On: on the open field maps (the Suburbs, Parnitha, Nemea, Marathon, Peloponnese, Derveni, Argolis, " +
            "Isthmus of Corinth, Megara, Plataea, Mycenae, Olympia, Thermopylae, Thebes, Larissa, Delphi, Olympus, " +
            "Elasson) players of the other faction show as attackable, outside the map's safe areas and camp safe zones. " +
            "Your own faction can never be attacked there (only in the Duel Arena). Kills of the other faction pay " +
            "Honor, or Reputation while pvp.kill_pays_reputation is on. Off: every player shows as protected, as before. Towns, the Duel Arena, battlefields, Troy, " +
            "Parnassus and event maps are not changed by this switch."),
        new(ProtectLevelKey, Category, "PvP protection level", "level",
            ServerRateKind.Absolute, 30m, 0m, 200m, 1m, 20,
            "Game/PvpWorldAuthorityCatalog.cs (every faction PvP admission), Game/FactionPvp.cs",
            "Players at this level or below cannot attack or be attacked by the other faction on the open field " +
            "maps, the battlefields, Troy, Parnassus and the Cursed Zone (PVP-MAPS). 30 is the original game's rule (2008 server: no PK at level 30 or below). 0 = no protection."),
        new(KillHonorDailyCapKey, Category, "Honor / Reputation per day from faction kills", "points",
            ServerRateKind.Absolute, 200m, 0m, 5_000m, 10m, 30,
            "Game/GameClientHandler.FactionKillHonor.cs (kill credit)",
            "Most Honor (or Reputation, while pvp.kill_pays_reputation is on) one account can earn per day (UTC) " +
            "from killing the other faction on the open field maps, " +
            "the battlefields, Troy, Parnassus and the Cursed Zone (each while its PvP switch is on). " +
            "Each kill pays 20 minus the level gap (killer above the victim), as the original game did. Our own " +
            "rules on top (GENERATED): at most 30 per kill, the same victim account pays full once and half " +
            "once per 24 hours, then nothing (so killing your own second character earns almost nothing), and this " +
            "daily cap. 0 = nothing for kills."),
        // PVP-MAPS (the admin 28 Nov, console pv2 / pv3 o2): the same faction rule on the battlefields, Troy, Parnassus and
        // the Cursed Zone. Seeded 0 (frames byte-identical to before); the release SQL turns them on.
        new(BattlefieldsKey, Category, "Faction PvP on battlefields, Troy and Parnassus", "0/1",
            ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 40,
            "Game/FactionPvp.cs, Packets/PacketBuilder.PlayerWorld.cs, PacketBuilder.PlayerStatusUpdate.cs",
            "On: on Ni Mini Valley, Pindus Mountains, Troy and Parnassus players of the other faction show as " +
            "attackable, outside the map's safe areas (the Pindus bases, the Parnassus corners). Your own faction " +
            "can never be attacked there. Kills of the other faction pay Honor (Reputation while " +
            "pvp.kill_pays_reputation is on) with the same caps as the field maps " +
            "(pvp.kill_honor_daily_cap); battlefield kill points (battlefield.scoring) are paid on top, as before. " +
            "Lelantine Farm stays peaceful. Off: everyone shows as protected there, as before."),
        new(EventCursedKey, Category, "Faction PvP in the Cursed Zone", "0/1",
            ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 50,
            "Game/FactionPvp.cs, Packets/PacketBuilder.PlayerWorld.cs, PacketBuilder.PlayerStatusUpdate.cs",
            "On: in the Cursed Zone event maps players of the other faction show as attackable (your own faction " +
            "never); level 30 and below stay protected (pvp.protect_level). Kills of the other faction pay Honor " +
            "(Reputation while pvp.kill_pays_reputation is on) " +
            "with the same caps as the field maps. Off: everyone shows as " +
            "protected there, as before."),
        // PVP-MAPS (lead decision 28 Nov, GENERATED): Ni Mini, Troy and the Cursed Zone have no client safe area at
        // their arrival / revive points (both factions land on the same Cursed Zone point), so arrivals get a circle.
        new(ArrivalSafeRadiusKey, Category, "PvP safe circle at arrival points", "units",
            ServerRateKind.Absolute, 14m, 0m, 40m, 1m, 60,
            "Game/FactionPvp.cs (FactionPvpZones.ArrivalPoints), Game/PvpWorldAuthorityCatalog.cs",
            "A player within this many units of an arrival or revive point on Ni Mini Valley, Troy or the Cursed " +
            "Zone cannot attack or be attacked by another player there, and shows as protected. Same scale as " +
            "pvp.npc_safe_radius. 0 = off. Our own rule, not from the original game."),
        // KILL-REPUTATION (W58, the admin pv2d o2 "reputation only"): seeded 0 (Honor, as before); the lead turns it on.
        new(KillPaysReputationKey, Category, "Faction kills pay Reputation", "0/1",
            ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 35,
            "Game/GameClientHandler.FactionPvp.cs, Game/GameClientHandler.BattlefieldAwarder.cs, " +
            "State/PostgresGameStore.BattlefieldRounds.cs",
            "On: kills of the other faction pay Reputation (the character window's Reputation row) instead of " +
            "Honor, with the same amounts and caps (the per-day cap is pvp.kill_honor_daily_cap), and the game " +
            "prints its own \"Defeat hostile faction's ... Obtain N Reputation points\" line. The battlefield " +
            "Awarder's Reputation claims (Ni Mini, the Pindus faction reward; battlefield.reputation) also pay " +
            "Reputation. This is what the original game paid. Off: all of these pay Honor, as before. Medusa, " +
            "Wonderland, the Capital services, the Point Exchanger and the shop always use Honor; Atlantis follows " +
            "'Atlantis pays Points' (atlantis.pays_points)."),
        // PVP-FACTION (K, lead 8 Dec 2026): the Duel Arena ring as a hot row (was env-only GODSWAR_DUEL_ARENA_PVP).
        // Seeded 1 = live's behaviour; an explicit GODSWAR_DUEL_ARENA_PVP=0 still forces it off (ArenaFeatureGates).
        new(DuelArenaKey, Category, "Duel Arena ring PvP (any faction)", "0/1",
            ServerRateKind.Absolute, 1m, 0m, 1m, 1m, 5,
            "Game/ArenaFeatureGates.cs, Game/GameSessionRegistry.DuelArenaPvp.cs, Game/DuelArenaPkMode.cs",
            "Lets players fight in the Duel Arena ring, the combat floor of the Arena map (not its waiting area). " +
            "On: any two players who are not in the same party may fight there, including the same faction; this " +
            "is the only place your own faction can be hurt. Damage over time, stuns and other controls from the " +
            "ring end when either player leaves it. Off: the Arena is a safe map."),
    ];

    public static bool OpenWorldEnabled => ServerRates.Current.Absolute(OpenWorldKey) == 1;

    public static int ProtectLevel => (int)Math.Clamp(ServerRates.Current.Absolute(ProtectLevelKey), 0m, 200m);

    public static bool BattlefieldsEnabled => ServerRates.Current.Absolute(BattlefieldsKey) == 1;

    public static bool EventCursedEnabled => ServerRates.Current.Absolute(EventCursedKey) == 1;

    public static decimal ArrivalSafeRadius =>
        Math.Clamp(ServerRates.Current.Absolute(ArrivalSafeRadiusKey), 0m, 40m);

    public static bool KillPaysReputation => ServerRates.Current.Absolute(KillPaysReputationKey) == 1;

    public static bool DuelArenaEnabled => ServerRates.Current.Absolute(DuelArenaKey) == 1; // PVP-FACTION (K)

    public static int KillHonorDailyCap =>
        (int)Math.Clamp(ServerRates.Current.Absolute(KillHonorDailyCapKey), 0m, 5_000m);
}

/// <summary>
/// FACTION-PVP: where faction PvP is shown to the client, and the client's own safe rectangles.
/// </summary>
/// <remarks>
/// The rectangles are the client's <c>AddressConfig.ini</c> SafeArea rows (seeded as <see cref="MapTemplateSeeds.SafeAreas"/>,
/// the same as <c>public.map_safe_areas</c>). SAFE-ZONES-DB (the admin 8 Dec 2026, request L): the server now reads them from
/// <c>public.pvp_safe_areas</c> (seeded with exactly these; hot, see <see cref="PvpSafeZones"/>) and keeps the seed as
/// the fallback. The client itself still prints "Enter/Exit safe area!" from its own file (GodsWar.exe 0x4BD390), so a
/// zone added or moved in the database protects players without that client line. The containment
/// test copies that routine: x1 &lt; x &lt; x2 and z2 &lt; z &lt; z1 (strict), attribute 2 = both factions, otherwise the
/// one camp it names.
/// </remarks>
internal static class FactionPvpZones
{
    /// <summary>
    /// The open field maps (client MapMode 0, shared by both factions). Battlefields, Lelantine Farm, Troy, Parnassus,
    /// the arena, event maps and instances keep their own rules and are not in this list.
    /// </summary>
    public static FrozenSet<byte> FieldMaps { get; } = new byte[]
    {
        2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 16, 17, 18, 19, 20, 21, 22,
    }.ToFrozenSet();

    /// <summary>PVP-MAPS pv2: Ni Mini Valley 34, Pindus 38, Troy 44, Parnassus 68 (switch pvp.battlefields).</summary>
    public static FrozenSet<byte> BattleMaps { get; } = new byte[] { 34, 38, 44, 68 }.ToFrozenSet();

    /// <summary>PVP-MAPS pv3 part A: the Cursed Zone maps 24, 28 and 29 (switch pvp.event_cursed).</summary>
    public static FrozenSet<byte> CursedMaps { get; } = new byte[] { 24, 28, 29 }.ToFrozenSet();

    /// <summary>PVP-MAPS: Lelantine Farm 42 stays peaceful (IGG: "PvP mode is not allowed in battle"); the server refuses.</summary>
    public const byte LelantineFarmMapId = 42;

    /// <summary>
    /// PVP-MAPS: arrival and revive points that have no client safe rectangle. Ni Mini: the two transporter arrivals
    /// (BattlefieldTransporterProtocol); Troy: the beach arrival (TroyEvent); Cursed Zone 29: the shared arrival = the
    /// captured revive landing and the five in-map hop landings (CursedLandTransportProtocol); 24 and 28: their only
    /// known point (Address.ini "To Main City", the GM teleport spot). Pindus and Parnassus arrivals are inside rectangles.
    /// SAFE-ZONES-DB: the compiled fallback; public.pvp_arrival_safe_points (seeded with exactly these) wins when it has rows.
    /// </summary>
    public static FrozenDictionary<short, (float X, float Z)[]> ArrivalPoints { get; } =
        new Dictionary<short, (float X, float Z)[]>
        {
            [34] = [(216f, -220f), (136f, -4f)],
            [44] = [(Application.Troy.TroyEvent.ArrivalX, Application.Troy.TroyEvent.ArrivalZ)],
            [29] = [(-196f, 44f), (-167f, 125f), (-130f, 50f), (-50f, 169f), (60f, 140f), (180f, 150f)],
            [24] = [(-194f, -45f)],
            [28] = [(-194f, -45f)],
        }.ToFrozenDictionary();

    /// <summary>PVP-MAPS: inside an arrival circle (<c>pvp.arrival_safe_radius</c>; 0 = off).</summary>
    public static bool InArrivalCircle(short mapId, float x, float z) =>
        InArrivalCircle(FactionPvpRules.ArrivalSafeRadius, mapId, x, z);

    /// <summary>
    /// SAFE-ZONES-DB: the points come from <see cref="PvpSafeZones.Current"/> (the database, else <see cref="ArrivalPoints"/>).
    /// A point's own radius (set in the editor) wins; a point without one uses <paramref name="radius"/> (the rate).
    /// Radius 0 = no circle.
    /// </summary>
    internal static bool InArrivalCircle(decimal radius, short mapId, float x, float z)
    {
        if (!PvpSafeZones.Current.Points.TryGetValue(mapId, out var points) ||
            !float.IsFinite(x) || !float.IsFinite(z))
        {
            return false;
        }

        foreach (var point in points)
        {
            var r = point.Radius ?? radius;
            if (r <= 0m)
            {
                continue;
            }

            var limit = (double)r * (double)r;
            var dx = (double)point.X - x;
            var dz = (double)point.Z - z;
            if (dx * dx + dz * dz <= limit)
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsFieldMap(byte mapId) => FieldMaps.Contains(mapId);

    /// <summary>
    /// PVP-MAPS: every map that can carry faction PvP (field, battle and Cursed Zone maps), whatever the switches say.
    /// The server's own refusals (safe rectangles, level protection) apply on all of them, always: pure tightening.
    /// </summary>
    public static bool IsFactionPvpFamily(short mapId) =>
        mapId is >= 0 and <= byte.MaxValue &&
        (FieldMaps.Contains((byte)mapId) || BattleMaps.Contains((byte)mapId) || CursedMaps.Contains((byte)mapId));

    /// <summary>PVP-MAPS: true when this map's switch shows faction PvP to the client now.</summary>
    public static bool IsFactionPvpOn(short mapId) =>
        mapId is >= 0 and <= byte.MaxValue &&
        (FieldMaps.Contains((byte)mapId) && FactionPvpRules.OpenWorldEnabled ||
         BattleMaps.Contains((byte)mapId) && FactionPvpRules.BattlefieldsEnabled ||
         CursedMaps.Contains((byte)mapId) && FactionPvpRules.EventCursedEnabled);

    /// <summary>The client's safe-area test (0x4BD390) for one position.</summary>
    public static bool InSafeArea(short mapId, byte camp, float x, float z)
    {
        // PVP-MAPS: field, battle and Cursed Zone maps (the Pindus bases and Parnassus corners now count). Lelantine
        // Farm is refused as a whole elsewhere.
        if (!IsFactionPvpFamily(mapId) ||
            !PvpSafeZones.Current.Rects.TryGetValue(mapId, out var rects) || // SAFE-ZONES-DB
            !float.IsFinite(x) || !float.IsFinite(z))
        {
            return false;
        }

        foreach (var rect in rects)
        {
            if (rect.X1 < x && rect.X2 > x && rect.Z1 > z && rect.Z2 < z &&
                (rect.Attribute is null or 2 || rect.Attribute == camp))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The 2008 server's level protection (MAX_LEVEL_LIMIT 30): at or below the level, no faction PvP.</summary>
    public static bool IsLevelProtected(GameCharacter character)
    {
        // PVP-MAPS: every faction PvP map. The battlefields, Troy and Parnassus admit Lv31+ / 50+ / 70+ only, so this
        // matters there only for GMs; the Cursed Zone admits Lv20+, so Lv20-30 are protected there (2008 rule).
        var limit = FactionPvpRules.ProtectLevel;
        return limit > 0 && character.Level <= limit && IsFactionPvpFamily(character.CurrentMap);
    }

    /// <summary>
    /// True when nobody may attack this player in faction PvP where he stands: a safe area, a north camp safe zone,
    /// the level protection, a peace item, or no faction. Map modes are the caller's business.
    /// </summary>
    public static bool IsProtectedHere(GameCharacter character, DateTimeOffset now) =>
        character.Camp is not (GameDefaults.SpartaCamp or GameDefaults.AthensCamp) ||
        InSafeArea(character.CurrentMap, character.Camp, character.PositionX, character.PositionZ) ||
        Application.North.NorthNpcSafeZone.Contains(character.CurrentMap, character.PositionX, character.PositionZ) ||
        InArrivalCircle(character.CurrentMap, character.PositionX, character.PositionZ) || // PVP-MAPS
        IsLevelProtected(character) ||
        character.PeaceUntil > now;
}

/// <summary>
/// FACTION-PVP: the PK-mode byte the client is told for a player (10021 spawn byte 0x50, 10166 status byte 232).
/// </summary>
/// <remarks>
/// GodsWar.exe 0x4A1D80 (see CAUSES.md): target mode 5 = "That player is under protection!" for everyone; any other
/// mode lets the other camp attack; a same-camp target in mode 1 (Peace) is refused by everyone. So an open field map
/// projects 1 (attackable by the enemy only) or 5 (protected here). The Duel Arena's Team mode 3 comes first; null keeps
/// the captured byte (5), so with <c>pvp.open_world</c> off every frame is byte-identical to the build before.
/// PVP-MAPS: the battle maps (<c>pvp.battlefields</c>) and the Cursed Zone (<c>pvp.event_cursed</c>) project the same way.
/// </remarks>
internal static class PlayerPkModeProjection
{
    internal const byte PeaceMode = 1;
    internal const byte ProtectedMode = 5;

    internal static byte? For(GameCharacter? character) => For(character, DateTimeOffset.UtcNow);

    internal static byte? For(GameCharacter? character, DateTimeOffset now)
    {
        if (DuelArenaPkMode.For(character) is { } arena)
        {
            return arena;
        }

        if (character is null ||
            !FactionPvpZones.IsFactionPvpOn(character.CurrentMap)) // PVP-MAPS: field (open_world), battle, Cursed
        {
            return null;
        }

        return FactionPvpZones.IsProtectedHere(character, now) ? ProtectedMode : PeaceMode;
    }
}

/// <summary>
/// FACTION-PVP: Honor for killing the other faction on the open field maps (PVP-MAPS: and on every faction PvP map
/// while its switch is on).
/// </summary>
/// <remarks>
/// Retail (2008 server <c>CPlayer::Dead</c>): an opposite-faction killer gains prestige max(0, 20 - (killer level -
/// victim level)); the victim loses nothing. That prestige is the client's Reputation row (character_base.prestige); W53 paid it as Honor, pvp.kill_pays_reputation (W58) pays it as Reputation. GENERATED anti-farm (the admin: no exploit
/// from killing your own alt): the top end is capped at 30, the same killer account / victim account pair pays full once
/// and half once per rolling 24 hours and then nothing, and each killer account earns at most
/// <c>pvp.kill_honor_daily_cap</c> per UTC day. Kept in memory: a server restart forgets the counts.
/// A kill of another character of the killer's own account pays nothing, except with account.multi_login = 1
/// (MULTILOGIN-POLICY ml4, the admin 26 Nov): then it is a pair like any other (full, half, then nothing; daily cap).
/// </remarks>
internal sealed class FactionKillHonorLedger
{
    public const int MaximumPerKill = 30;
    public static readonly TimeSpan PairWindow = TimeSpan.FromHours(24);

    public static FactionKillHonorLedger Shared { get; } = new();

    private readonly object _gate = new();
    private readonly Dictionary<(int Killer, int Victim), List<DateTimeOffset>> _pairs = new();
    private readonly Dictionary<int, (DateOnly Day, int Honor)> _daily = new();

    public static int BaseHonor(int killerLevel, int victimLevel) =>
        Math.Clamp(20 - (killerLevel - victimLevel), 0, MaximumPerKill);

    /// <summary>Records one kill and returns the Honor it pays (0 = nothing), with the reason for the log.</summary>
    public (int Honor, string Reason) Record(
        int killerAccountId,
        int victimAccountId,
        int killerLevel,
        int victimLevel,
        int dailyCap,
        DateTimeOffset now,
        bool sameAccountCounts = false) // MULTILOGIN-POLICY ml4: account.multi_login = 1
    {
        var baseHonor = BaseHonor(killerLevel, victimLevel);
        if (dailyCap <= 0)
        {
            return (0, "honor off");
        }
        if (killerAccountId == victimAccountId && !sameAccountCounts)
        {
            return (0, "same account");
        }

        lock (_gate)
        {
            var key = (killerAccountId, victimAccountId);
            if (!_pairs.TryGetValue(key, out var kills))
            {
                kills = [];
                _pairs[key] = kills;
            }
            kills.RemoveAll(time => now - time >= PairWindow);
            var earlier = kills.Count;
            kills.Add(now);

            var honor = earlier switch
            {
                0 => baseHonor,
                1 => baseHonor / 2,
                _ => 0
            };
            var day = DateOnly.FromDateTime(now.UtcDateTime);
            var spent = _daily.TryGetValue(killerAccountId, out var today) && today.Day == day ? today.Honor : 0;
            honor = Math.Clamp(Math.Min(honor, dailyCap - spent), 0, MaximumPerKill);
            _daily[killerAccountId] = (day, spent + honor);
            var reason = baseHonor == 0
                ? "level gap"
                : earlier >= 2
                    ? $"same victim account {earlier + 1}x in 24h"
                    : spent + honor >= dailyCap && honor < (earlier == 0 ? baseHonor : baseHonor / 2)
                        ? "daily cap"
                        : earlier == 1 ? "same victim account 2x in 24h (half)" : "full";
            return (honor, reason);
        }
    }
}
