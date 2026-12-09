using Godswar.Server.Application.Rates;

namespace Godswar.Server.Application.Characters;

// MULTICHAR (the admin 26 Nov: "also allow multiple characters under one account"; "4 or more").
// How many active characters one account may hold per realm. Two hot rates, the effective limit is the smaller:
//   account.character_slots            the admin's setting (retail 2.51 = 4: the 10002 role list holds 4 records).
//   account.character_slots_client_max what the deployed client can show and create. The stock exe lists 4 and its
//                                      Create button stops at SystemSetup.ini [GameLogic] RoleNum (1 until client
//                                      1.5.10 ships RoleNum=4), so this starts at 1 = exactly the old behaviour.
// Raising it above 4 needs a client with a longer role-list handler (16 fits one 2048-byte frame).
internal static class CharacterSlotLimits
{
    public const string SlotsKey = "account.character_slots";
    public const string ClientMaximumKey = "account.character_slots_client_max";
    public const int ProtocolMaximum = 16;
    public const int StockClientListRecords = 4;
    // ROLELIST-8 (the admin: patch the client to show 8; client 1.5.12 = release 22 = build 4108044): a client whose login
    // build (Login payload +132, carried to the game session by the legacy handoff) is at least this gets the full
    // N-record role list, N = min(Effective, FullListMaximum). 0 = off: every client gets the stock 4-record frame.
    public const string ListFullMinimumBuildKey = "account.list_full_min_build";
    public const int FullListMaximum = 8;
    private const string Category = "Accounts";

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(SlotsKey, Category, "Characters per account (per realm)", "characters", ServerRateKind.Absolute,
            4m, 1m, ProtocolMaximum, 1m, 1,
            "Application/Characters/CharacterSlotLimits.cs",
            "How many characters one account may keep in this realm. The original game showed 4. " +
            "The real limit is the smaller of this and 'Characters the game client can show'."),
        new(ClientMaximumKey, Category, "Characters the game client can show", "characters", ServerRateKind.Absolute,
            1m, 1m, ProtocolMaximum, 1m, 2,
            "Application/Characters/CharacterSlotLimits.cs",
            "How many characters the players' game client can list and create. 1 = one character per " +
            "account (the game until client 1.5.10). Set 4 once every player has client 1.5.10 or later " +
            "(RoleNum=4); the original client never shows more than 4."),
        new(ListFullMinimumBuildKey, Category, "Client build that can list more than 4 characters", "build",
            ServerRateKind.Absolute, 0m, 0m, 4_294_967_295m, 1m, 3,
            "Application/Characters/CharacterSlotLimits.cs",
            "0 = off: every client gets the original 4-character list. Otherwise the lowest client build (twice " +
            "patch.vn, as the login sends it) that shows up to 8 characters; 1.5.12 is 4108044. Older clients, and " +
            "clients whose build the game server does not know, keep the 4-character list.")
    ];

    /// <summary>
    /// ROLELIST-8: how many records this session's role list carries. 4 (the stock 500-byte frame) unless the rate is
    /// on, the session's login build is known and at least the rate, and more than 4 characters are allowed.
    /// </summary>
    public static int ListRecordsFor(uint? clientBuild)
    {
        var rates = ServerRates.Current; // one snapshot for the whole decision
        var minimum = rates.Absolute(ListFullMinimumBuildKey);
        if (minimum <= 0 || clientBuild is not { } build || build < minimum)
        {
            return StockClientListRecords;
        }

        var effective = Math.Clamp(
            Math.Min((int)rates.Absolute(SlotsKey), (int)rates.Absolute(ClientMaximumKey)), 1, ProtocolMaximum);
        return Math.Max(StockClientListRecords, Math.Min(effective, FullListMaximum));
    }

    /// <summary>The number of active characters an account may hold in one realm right now.</summary>
    public static int Effective
    {
        get
        {
            var rates = ServerRates.Current;
            var slots = (int)rates.Absolute(SlotsKey);
            var client = (int)rates.Absolute(ClientMaximumKey);
            return Math.Clamp(Math.Min(slots, client), 1, ProtocolMaximum);
        }
    }
}
