using Godswar.Server.Application.Rates;

namespace Godswar.Server.Game;

/// <summary>
/// REPUTATION-FEATURES (W59, the admin pv2e o1 "move them all to real Reputation"): the features that call their balance
/// "Reputation" but used the Honor balance (medusa_honor_points) move to the real Reputation (character_base.prestige,
/// the character window's "Repu" row; W58 made faction kills pay it):
/// the Exchange Mentor's Reputation -> B-Gold (314-316), the Rookie Growth Reputation condition, the marriage fines
/// (forced end 200, annulment 100 each) and Pan's Envoy part 6 (400). One hot switch, seeded 0 (Honor, as before).
/// </summary>
internal static class ReputationFeatures
{
    public const string Category = "Reputation";
    public const string UsePrestigeKey = "reputation.features_use_prestige";

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(UsePrestigeKey, Category, "Reputation features use real Reputation", "0/1",
            ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 10,
            "Game/GameClientHandler.ReputationExchange.cs, State/RookieGrowthCatalog.cs, " +
            "Infrastructure/Characters/PostgresMarriageStore.cs, Game/GameClientHandler.PanInvitation.cs",
            "On: the Exchange Mentor's Reputation for B-Gold, the Rookie Growth Reputation goal, the marriage " +
            "fines (200 to end it alone, 100 each to annul) and Pan's Envoy part 6 (400) use the Reputation row " +
            "of the character window (what faction kills pay), not Honor. Not enough Reputation = refused, as " +
            "before. Off: they use Honor, as before. Medusa, the Atlantis / Wonderland titles, the Capital " +
            "services, the Point Exchanger and the shop always use Honor."),
    ];

    public static bool UsePrestige => ServerRates.Current.Absolute(UsePrestigeKey) == 1;

    /// <summary>The balance column these features spend or check (read once per operation).</summary>
    public static string Column(bool usePrestige) => usePrestige ? "prestige" : "medusa_honor_points";

    /// <summary>
    /// One atomic spend from the chosen balance; RETURNING the balance after, or nothing when short. Honor also moves
    /// its reward revision, as before; prestige has none.
    /// </summary>
    public static string SpendSql(bool usePrestige) => usePrestige
        ? """
          UPDATE public.character_base
          SET prestige = prestige - @n
          WHERE id = @c AND COALESCE(prestige, 0) >= @n
          RETURNING prestige;
          """
        : """
          UPDATE public.character_base
          SET medusa_honor_points = medusa_honor_points - @n, medusa_reward_revision = medusa_reward_revision + 1
          WHERE id = @c AND COALESCE(medusa_honor_points, 0) >= @n
          RETURNING medusa_honor_points;
          """;
}
