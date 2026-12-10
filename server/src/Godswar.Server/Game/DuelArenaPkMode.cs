using Godswar.Server.Domain.World.Content;
using Godswar.Server.State;

namespace Godswar.Server.Game;

/// <summary>
/// DUEL-ARENA (26 Nov 2026, the admin: "Cant attack player in duel arena - invalid target"): the PK-mode byte the
/// client is told for a player on the Duel Arena map.
/// </summary>
/// <remarks>
/// The 2.51 client decides on its own whether a player may be attacked, before any attack frame is sent
/// (GodsWar.exe hostile-player helper 0x4A1D80, used by basic attack and by the skill target check 0x496FB0 whose
/// refusal prints <c>Skill03</c> "Invalid target"). It reads the target's PK-mode byte (wire byte 0x50 of the
/// 10021 spawn, byte 232 of 10166): mode 5 is "That player is under protection!" whatever the faction; another
/// camp is otherwise accepted; the same camp is accepted unless the target is in mode 1 or the local player is in
/// mode 1 (Peace), mode 3 (Team: party members refused, PK_CODE11) or mode 4 (Guild: guild members refused). Every
/// player is sent the captured mode 5, so nobody could be targeted in the arena.
/// <para>
/// The client's own <c>AddressConfig.ini</c> gives map 57 (Arena) <c>MapMode=3</c> (capitals and safe maps 5),
/// so the arena projects Team mode 3 for every player on map 57, local and remote: anyone may be attacked
/// except members of the attacker's own party, which is the IGG rule (igg-acid=372: "Players who have teamed up
/// will not be able to cause damage to teammates"). The server still decides every hit
/// (<see cref="GameSessionRegistry.EvaluatePlayerPvpAdmission"/>): only on the combat floor, never inside one
/// party. The whole map gets the byte (not only the floor) because the floor and the waiting area are separate
/// walkable areas reached only by teleport or revive, so a player crossing between them is never left with a
/// stale byte; in the waiting area the client may swing but the server refuses the hit.
/// </para>
/// With <c>GODSWAR_DUEL_ARENA_PVP</c> off, or on any other map, nothing changes (the captured byte stays).
/// </remarks>
internal static class DuelArenaPkMode
{
    /// <summary>The client's Team mode (PK_MODE3).</summary>
    internal const byte TeamMode = 3;

    internal static byte? For(GameCharacter? character) =>
        character is not null &&
        character.CurrentMap == DuelArenaCombatArea.MapId &&
        ArenaFeatureGates.DuelArenaPvp
            ? TeamMode
            : null;
}
