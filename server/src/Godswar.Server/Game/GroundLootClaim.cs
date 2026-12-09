namespace Godswar.Server.Game;

/// <summary>
/// IG6 (2026-11-25): which pending ground drop a C2S 10056 descriptor may claim. The installed client sends 10056 both
/// for a real pickup and as an echo of a bag record (after any pickup it re-sends its stacks), and both name only the
/// item id: the ground key it echoes is stack garbage. Before this rule any echo of a stack the player already carries
/// claimed a pending drop of that item from any of the player's corpses, so items the AFK auto-loot filter skipped (or a
/// player left on a corpse) were picked up anyway. A real pickup always follows the client opening that drop (C2S 10050,
/// answered by S2C 10050), so an id-only match now needs that drop opened. An exact ground-key match still wins alone.
/// <c>GODSWAR_LOOT_ID_CLAIM_ANY=1</c> restores the old rule (any pending drop of the item).
/// </summary>
internal static class GroundLootClaim
{
    internal static readonly bool AnyIdClaim =
        Environment.GetEnvironmentVariable("GODSWAR_LOOT_ID_CLAIM_ANY") == "1";

    internal static bool Accepts(bool matchesGroundKey, bool sameItem, bool opened) =>
        Accepts(matchesGroundKey, sameItem, opened, AnyIdClaim);

    internal static bool Accepts(bool matchesGroundKey, bool sameItem, bool opened, bool anyIdClaim) =>
        matchesGroundKey || (sameItem && (opened || anyIdClaim));
}
