using Godswar.Server.State;

namespace Godswar.Server.Domain.World.Content;

/// <summary>
/// Free-revive landing points, keyed by death map and faction where applicable.
/// Most maps use their captured landing; faction-specific routes can instead
/// place a revived character at a destination camp on another map.
/// <para>
/// Only capture-proven rows belong here. A map without a row keeps the camp
/// capital fallback in <c>GameDefaults.InitializeStartingLocation</c>, and the
/// revive trace logs the fallback so a missing map is visible instead of
/// silently wrong.
/// </para>
/// </summary>
internal static class ReviveLandingCatalog
{
    /// <param name="MapId">Map the character is placed on after reviving.</param>
    /// <param name="X">Landing X.</param>
    /// <param name="Z">Landing Z.</param>
    internal readonly record struct ReviveLanding(byte MapId, float X, float Z);

    /// <summary>
    /// Captured landing points, one per map the character can die on, unless a
    /// faction-specific route overrides the landing.
    /// </summary>
    /// <remarks>
    /// Athens city (map 1), captured 2026-09-15. A character killed there
    /// received the 28-byte landing frame
    /// <c>1C002227 8F040000 0000A041 00000000 0000C8C2 01000100 01000000</c>:
    /// object 1167 at x = 20, y = 0, z = -100. See
    /// docs/death-revive-capture-20260915.md.
    /// <para>
    /// Megara (map 18), captured 2026-09-25 at 00:13:20. A character killed
    /// there answered the revive prompt with <c>C2S 10028 {a7, type 2}</c> and
    /// the server returned
    /// <c>1C002227 A7000000 00006042 00000000 0000B042 12001200 01000000</c>:
    /// object 167 at x = 56, y = 0, z = 88. The word at +20 is the same field
    /// in both frames and reads 0x0012 here against 0x0001 for Athens, which is
    /// how the landing map is identified.
    /// </para>
    /// <para>
    /// The Cursed Land (map 29), captured 2026-10-04 at 10:00:13, 10:01:07,
    /// 10:01:48, 10:02:10, 10:02:33 and 10:03:26. Six times the character the
    /// Event Transporter had just placed there died and answered the revive
    /// prompt with <c>C2S 10028 {596, 2}</c>, and six times the server returned
    /// the same 28-byte landing frame
    /// <c>1C002227 54020000 000044C3 00000000 00003042 1D001D00 01000000</c>:
    /// object 596 at x = -196, y = 0, z = 44, which is also the point the
    /// Event Transporter lands a character on. The word at +20 reads 0x001D, the
    /// map's own id, so this is a same-map revive.
    /// </para>
    /// </remarks>
    private static readonly ReviveLanding[] Landings =
    [
        new(MapId: 1, X: 20f, Z: -100f),
        new(MapId: 18, X: 56f, Z: 88f),
        new(MapId: 29, X: -196f, Z: 44f)
    ];

    /// <summary>Every capture-proven landing point, in capture order.</summary>
    public static IReadOnlyList<ReviveLanding> Captured => Landings;

    public static bool TryResolve(
        byte deathMap,
        byte camp,
        out ReviveLanding landing)
    {
        // Athens who die in Thermopylae (map 8) revive at its configured walk-in arrival.
        if (deathMap == 8 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 8, X: 212.16f, Z: -167.8f);
            return true;
        }

		// Sparta who die in Thermopylae (map 8) revive at its configured walk-in arrival.
        if (deathMap == 8 && camp == GameDefaults.SpartaCamp)
        {
            landing = new(MapId: 8, X: -129.0f, Z: -183.0f);
            return true;
        }

        // Sparta characters who die in Pindus (map 38) revive at the Spartan camp arrival.
        if (deathMap == 38 && camp == GameDefaults.SpartaCamp)
        {
            landing = new(MapId: 38, X: 14f, Z: 180f);
            return true;
        }
		
		// Athens characters who die in Pindus (map 38) revive at the Spartan camp arrival.
        if (deathMap == 38 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 38, X: 7f, Z: -184f);
            return true;
        }

        // Sparta characters who die in Nimini (map 34) revive at the Spartan camp arrival.
        if (deathMap == 34 && camp == GameDefaults.SpartaCamp)
        {
            landing = new(MapId: 34, X: 216f, Z: -220f);
            return true;
        }
		
		// Athens characters who die in Nimini (map 34) revive at the Athens camp arrival.
        if (deathMap == 34 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 34, X: 136f, Z: -4);
            return true;
        }

        // Athens characters who die in Megara (map 18) use its captured same-map revive landing.
        if (deathMap == 18 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 18, X: 56f, Z: 88f);
            return true;
        }

        // Athens characters who die at the Isthmus of Corinth (map 17) revive at Megara's configured arrival.
        if (deathMap == 17 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 18, X: 62.06f, Z: 201.44f);
            return true;
        }

        // Athens characters who die in Plataea (map 19) revive at Megara's configured walk-in arrival.
        if (deathMap == 19 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 18, X: 62.06f, Z: 201.44f);
            return true;
        }

        // Athens characters who die in Parnitha Port (map 12) revive at its configured walk-in arrival.
        if (deathMap == 12 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 12, X: 74.76f, Z: -218.54f);
            return true;
        }

        // Athens characters who die in Parnitha (map 3) revive at its configured walk-in arrival.
        if (deathMap == 3 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 3, X: 192.17f, Z: -36.15f);
            return true;
        }

        // Athens characters who die in Marathon (map 11) revive at its configured walk-in arrival.
        if (deathMap == 11 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 11, X: 212.02f, Z: 12.42f);
            return true;
        }

        // Athens characters who die in the Suburbs revive at the reviewed suburb arrival on map 1.
        if (deathMap == 1 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 1, X: 193f, Z: -120f);
            return true;
        }

        // Both factions who die on Olympus (map 21) revive at Larissa's configured arrival.
        if (deathMap == 21)
        {
            landing = new(MapId: 10, X: 172f, Z: 129f);
            return true;
        }

        // Both factions who die in Elasson (map 22) revive at Larissa's configured arrival.
        if (deathMap == 22)
        {
            landing = new(MapId: 10, X: 172f, Z: 129f);
            return true;
        }

        // Both factions revive in Larissa (map 10) at its configured walk-in arrival.
        if (deathMap == 10)
        {
            landing = new(MapId: 10, X: 172f, Z: 129f);
            return true;
        }

        // Both factions revive in Delphi Forest (map 20) at its configured walk-in arrival.
        if (deathMap == 20)
        {
            landing = new(MapId: 20, X: 126.92f, Z: -215.38f);
            return true;
        }

        // Athens revive in Olympia (map 7) at its reviewed walk-in arrival.
        if (deathMap == 7 && camp == GameDefaults.AthensCamp)
        {
            landing = new(MapId: 7, X: 83f, Z: 103f);
            return true;
        }

        // Sparta revive in Olympia (map 7) at its reviewed walk-in arrival.
        if (deathMap == 7 && camp == GameDefaults.SpartaCamp)
        {
            landing = new(MapId: 7, X: 136f, Z: 60f);
            return true;
        }

        // Both factions revive in Thebes (map 9) at its reviewed walk-in arrival.
        if (deathMap == 9)
        {
            landing = new(MapId: 9, X: 27.0f, Z: 87.0f);
            return true;
        }

        // Both factions revive in Mycenae (map 6) at its reviewed walk-in arrival.
        if (deathMap == 6)
        {
            landing = new(MapId: 6, X: -37f, Z: 29f);
            return true;
        }

        // Sparta's Suburbs (map 4) revive at the arrival by the Sparta exit.
        if (deathMap == 4 && camp == GameDefaults.SpartaCamp)
        {
            landing = new(MapId: 4, X: 102f, Z: -217f);
            return true;
        }

        // Nemea and its Nemean Forest subarea share map 5; Sparta deaths there revive at Nemea Square.
        if (deathMap == 5 && camp == GameDefaults.SpartaCamp)
        {
            landing = new(MapId: 5, X: -154f, Z: -186f);
            return true;
        }

        // Sparta characters killed in Peloponnesus (map 13) revive at its Camp.
        if (deathMap == 13 && camp == GameDefaults.SpartaCamp)
        {
            landing = new(MapId: 13, X: 36f, Z: 14f);
            return true;
        }

        // Sparta characters killed in Derveni, Megara, Argolis, or the Isthmus of Corinth revive at the Argolis camp.
        // Derveni is map 15; Argolis is map 16, with its captured Camp landing at x = -48, z = -112.
        if ((deathMap == 15 || deathMap == 18 || deathMap == 16 || deathMap == 17) && camp == GameDefaults.SpartaCamp)
        {
            landing = new(MapId: 16, X: -48f, Z: -112f);
            return true;
        }

        foreach (var candidate in Landings)
        {
            if (candidate.MapId == deathMap)
            {
                landing = candidate;
                return true;
            }
        }

        landing = default;
        return false;
    }
}
