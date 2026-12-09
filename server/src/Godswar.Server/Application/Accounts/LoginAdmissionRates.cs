using Godswar.Server.Application.Rates;

namespace Godswar.Server.Application.Accounts;

// NODELETE (the admin 26 Nov: "Is it possible to allow multi logging accounts?"): different accounts from one computer or
// one home connection were never limited after login. The only per-address rule is the one for connections that have
// not logged in yet (Networking/ConnectionAdmission.cs). It is now a hot server_rates row, read at every new
// connection, so a busy household can be given more room without a restart. The default is the old fixed value (4).
// One account logged in twice is unchanged: the newer login replaces the older one.
internal static class LoginAdmissionRateKeys
{
    public const string PreLoginPerIp = "network.prelogin_per_ip";
}

internal static class LoginAdmissionRates
{
    public const string Category = "Logins and connections";

    /// <summary>The value the server used before this row existed (NetworkRuntimeOptions default).</summary>
    public const int DefaultPreLoginPerIp = 4;

    /// <summary>The highest useful value: the per-prefix limit (32) applies to the same connections.</summary>
    public const int MaximumPreLoginPerIp = 32;

    /// <summary>The current limit (whole number, 1 .. 32).</summary>
    public static int PreLoginPerIp =>
        (int)Math.Clamp(ServerRates.Current.Absolute(LoginAdmissionRateKeys.PreLoginPerIp), 1, MaximumPreLoginPerIp);

    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(LoginAdmissionRateKeys.PreLoginPerIp, Category, "Logins at once from one address", "connections",
            ServerRateKind.Absolute, DefaultPreLoginPerIp, 1m, MaximumPreLoginPerIp, 1m, 10,
            "Networking/ConnectionAdmission.cs",
            "How many game windows on one internet connection may be logging in at the same moment. Once a window " +
            "is logged in it no longer counts, so any number of different accounts can play from one home. One " +
            "account logged in twice still closes the older window."),
    ];
}
