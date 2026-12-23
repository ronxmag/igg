using System.Collections.Immutable;

namespace Godswar.Server.Domain.World.Content;

/// <summary>
/// Native Arena support dialogues observed at 16:33 on September 7.
/// Includes the subsequently captured Doorkeeper exit. Healing payments and
/// rewards are not inferred from the browsing responses.
/// </summary>
internal static class DuelArenaServiceProtocol
{
    public const int PhysicianDialogIndex = 32;
    public const int PindusPhysicianDialogIndex = 32;
    public const int PindusFullHpSubId = 100;
    public const int PindusFullMpSubId = 101;
    public const int PindusFullHpMpSubId = 102;
    public const int PindusFullHpResultSubId = 106;
    public const int PindusFullMpResultSubId = 105;
    public const int PindusFullHpMpResultSubId = 117;
    public const int PindusInsufficientFundsResultSubId = 118;
    public const int PindusFullHpSilver = 500;
    public const int PindusFullMpSilver = 300;
    public const int PindusFullHpMpSilver = 600;
    public const int DoorkeeperDialogIndex = 88;
    public const int AirDropDialogIndex = 95;
    public const int InitialRequestSubId = -1;
    public static ImmutableArray<int> PhysicianInitialMenu { get; } = [1, 100, 101, 102];
    public static ImmutableArray<int> SilentInitialAction { get; } = [-1];

    // DUEL-ARENA physician (26 Nov 2026, the admin: "Duel arena physician unavailable for healing"). The stock
    // client draws this service itself (UI/XML/NpcFun/NpcFunHpmp.lua, NPC_FLAG_SYS_HPMP = 32): Index 1 buttons
    // 100/101/102 = NF_L0_HM110-112 "Full HP (2500 Silver)" / "Full MP (1500 Silver)" / "Full HP and MP
    // (3000 Silver)"; Index 2 results 110/111/112 = NF_L0_HM104/103/107 ("I have filled your HP, and it cost
    // you 2500 Silver ...") and 118 = NF_L0_HM102 "Insufficient funds!". The prices are the client's own text.
    public const int FullHpSubId = 100;
    public const int FullMpSubId = 101;
    public const int FullHpMpSubId = 102;
    public const int FullHpResultSubId = 110;
    public const int FullMpResultSubId = 111;
    public const int FullHpMpResultSubId = 112;
    public const int InsufficientFundsResultSubId = 118;

    /// <summary>What a physician button restores, what it costs and which result line the client prints.</summary>
    public readonly record struct Treatment(bool Hp, bool Mp, int Silver, int ResultSubId);

    public static bool TryGetPindusTreatment(int subId, out Treatment treatment)
    {
        treatment = subId switch
        {
            PindusFullHpSubId => new(true, false, PindusFullHpSilver, PindusFullHpResultSubId),
            PindusFullMpSubId => new(false, true, PindusFullMpSilver, PindusFullMpResultSubId),
            PindusFullHpMpSubId => new(true, true, PindusFullHpMpSilver, PindusFullHpMpResultSubId),
            _ => default
        };
        return treatment.Silver > 0;
    }

    public static bool TryGetTreatment(int subId, out Treatment treatment)
    {
        treatment = subId switch
        {
            FullHpSubId => new(true, false, 2_500, FullHpResultSubId),
            FullMpSubId => new(false, true, 1_500, FullMpResultSubId),
            FullHpMpSubId => new(true, true, 3_000, FullHpMpResultSubId),
            _ => default
        };
        return treatment.Silver > 0;
    }

    public static bool IsCapturedRoute(NpcDialogueRouteDefinition route)
    {
        if (route.Behavior != NpcDialogueBehavior.DuelArenaServices ||
            route.RouteOrder != 0 || route.NpcKey != route.ClientScriptKey ||
            route.InitialMenuSubIds.IsDefault)
        {
            return false;
        }

        return (route.NpcKey, route.DialogIndex) switch
        {
            (DuelArenaCapturedLayout.PhysicianNpcKey, PhysicianDialogIndex) =>
                route.InitialMenuSubIds.SequenceEqual(PhysicianInitialMenu),
            (DuelArenaCapturedLayout.DoorkeeperNpcKey, DoorkeeperDialogIndex) or
            (DuelArenaCapturedLayout.AirDropNpcKey, AirDropDialogIndex) =>
                route.InitialMenuSubIds.SequenceEqual(SilentInitialAction),
            _ => false
        };
    }

    public static bool IsAllowed(NpcSpawnDefinition npc, NpcDialogueRouteDefinition route) =>
        npc.MapId == DuelArenaCapturedLayout.MapId &&
        npc.NpcKey == route.NpcKey && IsCapturedRoute(route) &&
        (npc.NpcKey, npc.InteractionId) is
            (DuelArenaCapturedLayout.PhysicianNpcKey, DuelArenaCapturedLayout.PhysicianNpcId) or
            (DuelArenaCapturedLayout.DoorkeeperNpcKey, DuelArenaCapturedLayout.DoorkeeperNpcId) or
            (DuelArenaCapturedLayout.AirDropNpcKey, DuelArenaCapturedLayout.AirDropNpcId);

    public static bool IsInitialRequest(int subId, IReadOnlyList<int> arguments) =>
        subId == InitialRequestSubId &&
        arguments.Count == DuelArenaTransporterProtocol.FunctionArgumentCount &&
        arguments.Take(DuelArenaCapturedTransportProtocol.MeaningfulArgumentCount)
            .All(static argument => argument == -1);
}
