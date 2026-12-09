using Godswar.Server.Domain.World.Content;
using Godswar.Server.Networking;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

/// <summary>NPC-QUESTS-ROW (family B route a): the menu + "Quests" row behind <see cref="NpcQuestsRow"/>.</summary>
internal sealed partial class GameClientHandler
{
    /// <summary>
    /// The NPC's own top-level functions when it may carry the Quests row: the same NPCs the ordinary open answers with
    /// a function menu (scripted dialogue or published routes), owning 1 or 2 functions so the row still fits the
    /// three-function field, and none of them already 124. <c>null</c> for every NPC the open answers some other way
    /// (wishing pool, Cursed Land actors, capital services, guild registrar, Zeus gift, Duel Arena).
    /// </summary>
    private async ValueTask<int[]?> ResolveNpcQuestsRowFunctionsAsync(
        NpcSpawnDefinition npc,
        CancellationToken cancellationToken)
    {
        // O53: Hera's Labyrinth Zeus' Envoy (Labyrinth_006 / Labyrint2_006, responder of 275 / 1275) owns only
        // "Return to Capital" (97). Its open is answered by the Hera handler, which asks for the row itself; this
        // answer lets the 124 click be claimed here too. IsZeusEnvoy is false while GODSWAR_HERA_LABYRINTH is off.
        if (HeraLabyrinthProtocol.IsZeusEnvoy(npc))
        {
            return [HeraLabyrinthProtocol.HomeFunction];
        }

        if (IsWishingPool(npc) ||
            CursedLandTransportProtocol.TryGetInMapFunction(npc.NpcKey, out _) ||
            CapitalNpcServiceProtocol.TryResolve(npc, out _) ||
            IsGuildRegistrar(npc) ||
            IsZeusGiftEndpoint(npc) ||
            npc.MapId == DuelArenaCapturedLayout.MapId)
        {
            return null;
        }

        int[] functions;
        if (ResolveScriptedNpcDialogues(npc) is { } scripted)
        {
            functions = [.. scripted.Keys];
        }
        else
        {
            var (routes, _) = await ResolveNpcDialogueRoutesAsync(npc, cancellationToken);
            if (routes.Count == 0 ||
                routes.Any(route =>
                    !string.Equals(route.ClientScriptKey, npc.NpcKey, StringComparison.Ordinal) ||
                    DuelArenaCapturedTransportProtocol.IsCapturedRoute(route) ||
                    route.Behavior == NpcDialogueBehavior.DuelArenaServices ||
                    DuelArenaExitProtocol.IsRoute(route)))
            {
                return null;
            }

            functions = [.. routes.Select(static route => route.DialogIndex).Distinct()];
        }

        return functions.Length is >= 1 and <= 2 && !functions.Contains(NpcQuestsRow.QuestsFunction)
            ? functions
            : null;
    }

    /// <summary>
    /// Called from the open when the NPC has a quest for this character. With the gate on for this client, an NPC that
    /// owns functions opens its menu plus row 124 instead of the quest page (flags 0x200, as its ordinary menu).
    /// </summary>
    private async Task<bool> TrySendNpcMenuWithQuestsRowAsync(
        NpcSpawnDefinition npc,
        CancellationToken cancellationToken)
    {
        if (!NpcQuestsRow.ClientSupports(_clientBuild) ||
            await ResolveNpcQuestsRowFunctionsAsync(npc, cancellationToken) is not { } functions)
        {
            return false;
        }

        int[] rows = [.. functions, NpcQuestsRow.QuestsFunction];
        await _session.SendAsync(
            PacketBuilder.NpcDialogOpenAck(npc.InteractionId, rows, npc.NpcKey),
            cancellationToken,
            "NpcQuestsRowMenu");
        Console.WriteLine(
            $"[npc] quests-row open npc={npc.InteractionId} key={npc.NpcKey} rows=[{string.Join(',', rows)}]");
        QuestFrameTrace.Append(
            $"[npc] dialog open branch=quests-row npc={npc.InteractionId} key={npc.NpcKey}",
            []);
        return true;
    }

    /// <summary>
    /// A click on row 124. Only claimed for a session the gate admits and an NPC that may carry the row; anything else
    /// falls through to the existing handlers unchanged. The quests are checked again: still on offer -> the quest page
    /// (10067 flags 3, the page the open used to send); none left -> the NPC's ordinary menu, so the window shows what
    /// the NPC offers now rather than nothing.
    /// </summary>
    private async Task<bool> TryHandleNpcQuestsRowClickAsync(
        uint npcId,
        int dialogIndex,
        CancellationToken cancellationToken)
    {
        if (dialogIndex != NpcQuestsRow.QuestsFunction ||
            !NpcQuestsRow.ClientSupports(_clientBuild) ||
            !TryResolveMapNpc(npcId, out var npc) ||
            await ResolveNpcQuestsRowFunctionsAsync(npc, cancellationToken) is not { } functions)
        {
            return false;
        }

        if (HasQuestFunctionFor(npc.InteractionId))
        {
            await _session.SendAsync(
                PacketBuilder.NpcQuestDialogOpenAck(npc.InteractionId, npc.NpcKey),
                cancellationToken,
                "NpcQuestsRowQuestPage");
            Console.WriteLine($"[npc] quests-row click -> quest page npc={npc.InteractionId} key={npc.NpcKey}");
            return true;
        }

        await _session.SendAsync(
            PacketBuilder.NpcDialogOpenAck(npc.InteractionId, functions, npc.NpcKey),
            cancellationToken,
            "NpcQuestsRowNoQuestMenu");
        Console.WriteLine(
            $"[npc] quests-row click, no quest left -> menu npc={npc.InteractionId} key={npc.NpcKey} " +
            $"rows=[{string.Join(',', functions)}]");
        return true;
    }
}
