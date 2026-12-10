using Godswar.Server.Domain.World.Content;
using Godswar.Server.Networking;

namespace Godswar.Server.Game;

/// <summary>NPC-OPEN (W62): the open-message fix behind <see cref="NpcIdleDescription"/>.</summary>
internal sealed partial class GameClientHandler
{
    /// <summary>
    /// Family A: a GM-placed NPC that matched nothing (no GM dialogue, no published dialogue, no quest for this
    /// player) opens its own description page instead of nothing.
    /// </summary>
    private async Task<bool> TrySendGmPlacedDescriptionOpenAsync(
        NpcSpawnDefinition npc,
        CancellationToken cancellationToken)
    {
        if (!NpcIdleDescription.On || !NpcIdleDescription.IsGmPlaced(npc.MapId, npc.NpcKey))
        {
            return false;
        }

        await SendNpcDescriptionOpenAsync(npc, cancellationToken);
        QuestFrameTrace.Append(
            $"[npc] dialog open branch=gm-description npc={npc.InteractionId} key={npc.NpcKey}",
            []);
        return true;
    }
}
