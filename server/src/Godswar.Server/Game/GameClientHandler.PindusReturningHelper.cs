using Godswar.Server.Domain.World.Content;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private async Task HandlePindusReturningHelperActionAsync(
        NpcSpawnDefinition npc,
        int dialogIndex,
        int subId,
        CancellationToken cancellationToken)
    {
        if (_character is null ||
            _character.CurrentMap != PindusReturningHelperProtocol.MapId ||
            dialogIndex != PindusReturningHelperProtocol.TeleportFunction ||
            !PindusReturningHelperProtocol.IsReturningHelper(npc.MapId, npc.NpcKey) ||
            !PindusReturningHelperProtocol.IsFactionHelper(npc.NpcKey, _character.Camp))
        {
            Console.WriteLine(
                "[pindus] ignored invalid return action " +
                $"npc={npc.InteractionId} key={npc.NpcKey} " +
                $"map={_character?.CurrentMap} dialog={dialogIndex} sub={subId}");
            return;
        }

        if (subId == PindusReturningHelperProtocol.InitialRequestSubId)
        {
            await _session.SendAsync(
                PacketBuilder.NpcFunctionActionResponse(
                    npc.InteractionId,
                    PindusReturningHelperProtocol.TeleportFunction,
                    PindusReturningHelperProtocol.OpeningMenu(npc.NpcKey)),
                cancellationToken,
                "PindusReturningHelperMenu");
            Console.WriteLine(
                $"[pindus] returning helper menu opened npc={npc.InteractionId} " +
                $"key={npc.NpcKey}");
            return;
        }

        if (subId != PindusReturningHelperProtocol.ReturnSubId(npc.NpcKey) ||
            !PindusReturningHelperProtocol.TryResolveCapital(
                _character.Camp,
                out var targetMapId,
                out var targetX,
                out var targetZ))
        {
            Console.WriteLine(
                $"[pindus] ignored invalid return selection npc={npc.InteractionId} " +
                $"key={npc.NpcKey} sub={subId}");
            return;
        }

        var outcome = await TryBeginMapTransitionAsync(
            targetMapId,
            targetX,
            targetZ,
            $"npc-pindus-return:{npc.NpcKey}",
            cancellationToken);
        if (outcome == SceneTransitionOutcome.CommittedRequiresReconnect)
        {
            return;
        }

        if (outcome != SceneTransitionOutcome.CommittedAwaitingReadiness)
        {
            Console.Error.WriteLine(
                "[pindus] return transition rejected " +
                $"character={_character.Name} npc={npc.InteractionId} " +
                $"target={targetMapId}");
            return;
        }

        Console.WriteLine(
            "[pindus] returned character=" + _character.Name +
            $" npc={npc.InteractionId} map={PindusReturningHelperProtocol.MapId}->{targetMapId}");
    }
}
