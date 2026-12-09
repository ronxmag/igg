using System.Buffers.Binary;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Infrastructure.EventsNpc;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private async Task HandleDuelArenaServiceAsync(
        GamePacket packet,
        NpcSpawnDefinition npc,
        NpcDialogueRouteDefinition route,
        int dialogIndex,
        int subId,
        IReadOnlyList<int> arguments,
        CancellationToken cancellationToken)
    {
        if (!CanUseCapturedArenaNpc(npc) ||
            !DuelArenaServiceProtocol.IsAllowed(npc, route) ||
            packet.Length != DuelArenaTransporterProtocol.ActionPacketBytes ||
            packet.Buffer.Length != DuelArenaTransporterProtocol.ActionPacketBytes ||
            dialogIndex != route.DialogIndex ||
            BinaryPrimitives.ReadInt32LittleEndian(packet.Buffer.AsSpan(12)) != dialogIndex)
        {
            return;
        }

        if (DuelArenaServiceProtocol.IsInitialRequest(subId, arguments))
        {
            if (dialogIndex == DuelArenaServiceProtocol.PhysicianDialogIndex)
            {
                await _session.SendAsync(
                    PacketBuilder.CapturedNpcFunctionActionResponse(
                        npc.InteractionId, dialogIndex,
                        DuelArenaServiceProtocol.PhysicianInitialMenu.ToArray()),
                    cancellationToken, "DuelArenaPhysicianMenu");
            }
            else if (DuelArenaExitProtocol.IsRoute(route))
            {
                await HandleDuelArenaExitAsync(route, npc.InteractionId, cancellationToken);
            }
            // The captured AirDrop initial request received no menu response.
            return;
        }

        if (dialogIndex == DuelArenaServiceProtocol.PhysicianDialogIndex &&
            DuelArenaServiceProtocol.TryGetTreatment(subId, out var treatment))
        {
            await HandleDuelArenaPhysicianAsync(npc, dialogIndex, treatment, cancellationToken); // DUEL-ARENA
        }
    }

    /// <summary>
    /// DUEL-ARENA (26 Nov 2026): the Physician fills HP, MP or both for the Silver the client's own button text
    /// names (<see cref="DuelArenaServiceProtocol.TryGetTreatment"/>), like the Troy coordinator's HP recovery: one
    /// conditional Silver debit, a wallet repaint, then full vitals to the player and to the map. Nothing to fill
    /// costs nothing. Not enough Silver = the client's "Insufficient funds!" line, nothing taken.
    /// </summary>
    private async Task HandleDuelArenaPhysicianAsync(
        NpcSpawnDefinition npc,
        int dialogIndex,
        DuelArenaServiceProtocol.Treatment treatment,
        CancellationToken cancellationToken)
    {
        var character = _character!;
        bool needsTreatment;
        lock (character.VitalsSync)
        {
            needsTreatment = character.CurrentHp > 0 &&
                (treatment.Hp && character.CurrentHp < character.MaxHp ||
                 treatment.Mp && character.CurrentMp < character.MaxMp);
        }
        if (!needsTreatment)
        {
            await _registry.SendServerInfoAsync(_session, treatment.Hp && treatment.Mp
                    ? "Your HP and MP are already full."
                    : treatment.Hp ? "Your HP is already full." : "Your MP is already full.",
                cancellationToken);
            return;
        }

        if (EventsNpcRuntime.Store is null)
        {
            await _registry.SendServerInfoAsync(_session, "Treatment is temporarily unavailable.", cancellationToken);
            return;
        }

        var left = await RunEventsNpcAsync(tx => tx.TrySpendSilverAsync(treatment.Silver), (int?)null,
            cancellationToken);
        if (left is null)
        {
            Console.WriteLine(
                $"[duel-arena] physician refused character={character.Name} silver={treatment.Silver} (insufficient)");
            await _session.SendAsync(
                PacketBuilder.NpcFunctionActionResponse(npc.InteractionId, dialogIndex,
                    DuelArenaServiceProtocol.InsufficientFundsResultSubId),
                cancellationToken, "DuelArenaPhysicianInsufficientFunds");
            return;
        }

        try
        {
            await RefreshAfterEventsNpcAsync([], cancellationToken); // the new Silver balance
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The Silver is already taken: still heal (review fix), the wallet repaints on the next refresh.
            Console.WriteLine($"[duel-arena] physician wallet refresh failed character={character.Name}: {error.Message}");
        }

        var live = _character!;
        int hp, mp;
        bool healed;
        lock (live.VitalsSync)
        {
            // Killed by an arena opponent during the debit: nothing to heal, so the Silver goes back (review fix).
            healed = live.CurrentHp > 0;
            if (healed && treatment.Hp)
            {
                live.CurrentHp = live.MaxHp;
            }
            if (healed && treatment.Mp)
            {
                live.CurrentMp = live.MaxMp;
            }
            if (healed)
            {
                live.MarkVitalsChanged();
            }
            hp = live.CurrentHp;
            mp = live.CurrentMp;
        }

        if (!healed)
        {
            await RunEventsNpcAsync(async tx => (int?)await tx.AddSilverAsync(treatment.Silver), (int?)null,
                cancellationToken);
            Console.WriteLine(
                $"[duel-arena] physician refunded character={live.Name} silver={treatment.Silver} (dead before treatment)");
            try
            {
                await RefreshAfterEventsNpcAsync([], cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Console.WriteLine($"[duel-arena] physician wallet refresh failed character={live.Name}: {error.Message}");
            }
            return;
        }

        Console.WriteLine(
            $"[duel-arena] physician healed character={live.Name} hp={treatment.Hp} mp={treatment.Mp} " +
            $"silver={treatment.Silver} left={left} vitals={hp}/{mp}");
        await _session.SendAsync(PacketBuilder.PlayerVitalsUpdate(LocalPlayerObjectId, hp, mp), cancellationToken,
            "DuelArenaPhysicianSelf");
        await _registry.BroadcastToMapAsync(live.CurrentMap,
            PacketBuilder.PlayerVitalsUpdate(CurrentPlayerObjectId, hp, mp),
            cancellationToken, _session, "DuelArenaPhysicianWorld");
        await _session.SendAsync(
            PacketBuilder.NpcFunctionActionResponse(npc.InteractionId, dialogIndex, treatment.ResultSubId),
            cancellationToken, "DuelArenaPhysicianResult");
    }
}
