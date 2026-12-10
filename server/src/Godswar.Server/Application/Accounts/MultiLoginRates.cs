using Godswar.Server.Application.Rates;

namespace Godswar.Server.Application.Accounts;

// MULTILOGIN (the admin 26 Nov: "Is there any way to allow multiple characters log on at the same time under the same
// account? Would be great if we could enable this."). Two hot server_rates rows, read at every decision (7000 login,
// 10006 enter, the lifecycle and run checks), never cached:
//   account.multi_login               0 = the old rule (a new login of the account closes every other window of it);
//                                     1 = different characters of one account may play at once. The same character
//                                     twice still closes the older window (newer wins).
//   account.multi_login_max_sessions  how many windows (character select counts) one account may hold at once; when
//                                     full, the oldest window that has not entered a character closes, otherwise the
//                                     oldest in the world. Nobody is locked out after a crash.
// The switch is treated as off on the secure transport, the semantic gateway and with Redis player coordination:
// those paths are one character per account by design (slot-0 lifecycle, route and lease by account).
internal static class MultiLoginRateKeys
{
    public const string Enabled = "account.multi_login";
    public const string MaximumSessions = "account.multi_login_max_sessions";
}

internal static class MultiLoginRates
{
    public const string Category = "Logins and connections";
    public const int DefaultMaximumSessions = 2;
    public const int MaximumMaximumSessions = 8; // W52-DATA: 8 like the character slots (the admin ml6; was 4)

    /// <summary>The switch as stored (whole number 0 or 1). Callers also check the transport (see MultiLogin).</summary>
    public static bool Enabled => ServerRates.Current.Absolute(MultiLoginRateKeys.Enabled) >= 1m;

    /// <summary>Windows per account at once (1 .. 8).</summary>
    public static int MaximumSessions =>
        (int)Math.Clamp(ServerRates.Current.Absolute(MultiLoginRateKeys.MaximumSessions), 1, MaximumMaximumSessions);

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(MultiLoginRateKeys.Enabled, Category, "Several characters of one account online", "on/off",
            ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 20,
            "Game/GameClientHandler.MultiLogin.cs",
            "0 = off (as before: logging in again closes the account's other game window). 1 = one account may " +
            "play different characters in several game windows at the same time. Entering the same character in a " +
            "second window still closes the first. Changes apply to new logins; windows already open stay."),
        new(MultiLoginRateKeys.MaximumSessions, Category, "Game windows per account", "windows",
            ServerRateKind.Absolute, DefaultMaximumSessions, 1m, MaximumMaximumSessions, 1m, 21,
            "Game/GameSessionRegistry.AccountSessions.cs",
            "With 'Several characters of one account online' = 1: how many game windows one account may have open " +
            "at once (the character list counts). One more login closes the oldest window that is not in the " +
            "world yet, otherwise the oldest one."),
    ];
}
