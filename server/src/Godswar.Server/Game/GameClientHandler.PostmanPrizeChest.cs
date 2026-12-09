using Godswar.Server.Application.Npc;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Networking;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

/// <summary>MAIL-P0: the capital Postmen open the Prize Chest award tab (<see cref="PostmanPrizeChest"/>).</summary>
internal sealed partial class GameClientHandler
{
    /// <summary>
    /// Answered before the quest page, so a Postman with a quest for the player keeps it in the same open
    /// (flags 0x40 | 3). Returns false (nothing sent) when the switch is off or the NPC is not a capital Postman.
    /// </summary>
    private async Task<bool> TryHandlePostmanPrizeChestOpenAsync(
        NpcSpawnDefinition npc,
        int questFlags,
        CancellationToken cancellationToken)
    {
        if (!PostmanPrizeChest.IsCapitalPostman(npc.NpcKey) || !PostmanPrizeChest.On)
        {
            return false;
        }

        await _session.SendAsync(
            PacketBuilder.NpcPrizeChestDialogOpenAck(npc.InteractionId, npc.NpcKey, questFlags),
            cancellationToken,
            "PostmanPrizeChestOpenAck");
        await OnPrizeChestOpenedAsync(cancellationToken);
        _openCapitalShopService = null;
        Console.WriteLine(
            $"[mail-p0] postman prize chest open npc={npc.InteractionId} key={npc.NpcKey} " +
            $"questFlags={questFlags} character={_character?.Name ?? "<none>"}");
        QuestFrameTrace.Append(
            $"[npc] dialog open branch=postman-prize-chest npc={npc.InteractionId} key={npc.NpcKey}",
            []);
        return true;
    }
}
