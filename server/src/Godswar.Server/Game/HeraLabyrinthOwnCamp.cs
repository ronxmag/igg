using Godswar.Server.Application.Rates;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.State;

namespace Godswar.Server.Game;

/// <summary>
/// PVP-MAPS / LABYRINTH-OWN-CAMP (the admin pv3c, lead 30 Nov): Hera's Labyrinth has one map per faction - Athens_072 500 ->
/// Cyclades 30 (Athens), Sparta_072 501 -> Dodecanese 31 (Sparta) - but the entry was keyed by the NPC only, so a player
/// who walked into the enemy capital could click its transporter and join the other faction's map. Hot rate
/// <c>event.labyrinth_own_camp</c> (default 1, seeded by the server): the entry refuses a character whose REAL camp
/// (<see cref="GameCharacter.Camp"/>; a Hermes Hood changes nothing) does not own the map, with the transporter's own
/// "You are not qualified to go." (513), and a login saved on the other faction's map goes to the own capital.
/// GMs with the gate-bypass power still enter; GM /tp, /move and /summon are not checked.
/// </summary>
internal static class HeraLabyrinthOwnCamp
{
    public const string Category = "Event maps";
    public const string Key = "event.labyrinth_own_camp";

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(Key, Category, "Hera's Labyrinth: own faction only", "0/1",
            ServerRateKind.Absolute, 1m, 0m, 1m, 1m, 10,
            "Game/HeraLabyrinthOwnCamp.cs, Game/GameClientHandler.HeraLabyrinth.cs",
            "On: only Athenians can enter the Cyclades (Athens Event Transporter) and only Spartans the Dodecanese " +
            "(Sparta Event Transporter); a player of the other faction clicking the button is told \"You are not " +
            "qualified to go.\", and a character saved on the other faction's labyrinth logs in at his own capital. " +
            "GMs can still enter. Off: whoever clicks a capital's button enters its map, as before."),
    ];

    public static bool Enabled => ServerRates.Current.Absolute(Key) == 1;

    /// <summary>The camp that owns a labyrinth map (30 Athens, 31 Sparta), or null for any other map.</summary>
    public static byte? OwnerCamp(int mapId) => mapId switch
    {
        HeraLabyrinthProtocol.CycladesMapId => GameDefaults.AthensCamp,
        HeraLabyrinthProtocol.DodecaneseMapId => GameDefaults.SpartaCamp,
        _ => null,
    };

    /// <summary>True when the switch is on and this character may not be on (or enter) this labyrinth map.</summary>
    public static bool IsWrongCamp(GameCharacter character, int mapId) =>
        Enabled && OwnerCamp(mapId) is { } owner && character.Camp != owner;
}
