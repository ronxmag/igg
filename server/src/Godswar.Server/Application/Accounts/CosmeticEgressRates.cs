using Godswar.Server.Application.Rates;

namespace Godswar.Server.Application.Accounts;

// O48 (send-queue disconnect): another player's cast-start animation (the SkillCastVisual frame a viewer sees when a party
// member starts an intoned skill on a monster) went through the fail-closed exact path. When that frame could not be put
// in the viewer's reliable send queue at once (the queue was full, or another monster delivery for that viewer held its
// visibility gate at that moment) the server disconnected the VIEWER. On the Hemlock rig party members were dropped every
// 1-5 minutes in fights. With this switch on, such a frame is skipped for that viewer instead: the viewer misses one
// casting animation of someone else, and the skill's result, damage, HP and death frames are unchanged. The caster's own
// cast-start (self path) is never skipped. 0 = the old behaviour (disconnect).
internal static class CosmeticEgressRateKeys
{
    public const string CoalesceCosmetic = "network.coalesce_cosmetic";
}

internal static class CosmeticEgressRates
{
    /// <summary>1 = skip another player's cast-start frame for a busy viewer instead of disconnecting the viewer.</summary>
    public static bool SkipBusyViewerCastStart =>
        ServerRates.Current.Absolute(CosmeticEgressRateKeys.CoalesceCosmetic) == 1;

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(CosmeticEgressRateKeys.CoalesceCosmetic, LoginAdmissionRates.Category, "Keep busy players connected", "on/off",
            ServerRateKind.Absolute, 1m, 0m, 1m, 1m, 30,
            "Game/GameSessionRegistry.MonsterCastStartDelivery.cs",
            "1 = when a player's connection is busy (crowded fights, a slow computer), the server leaves out the casting " +
            "animation of other players for that player instead of disconnecting them. The skill's damage and effects still " +
            "arrive. 0 = the old way: that player is disconnected. Takes effect at once."),
    ];
}
