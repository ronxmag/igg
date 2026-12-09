using Godswar.Server.Application.Rates;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// ATLANTIS-TIMED: the Atlantis checks written before 2026-11-26 pin the clear-gated waves (every group in the central
/// room, the next one after the last kill). Runs live on timed waves by default (instance.atlantis_wave_interval_seconds
/// 50), so those checks run with the rate at 0 = exactly the behaviour they were written for. The timed behaviour has
/// its own check (AtlantisTimedWaveChecks).
/// </summary>
internal static class AtlantisClearGatedScope
{
    public static Func<Task> Wrap(Func<Task> run) => async () =>
    {
        var previous = ServerRates.Current;
        var values = previous.Values.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        values[ServerRateKeys.AtlantisWaveIntervalSeconds] = 0m;
        ServerRates.Install(ServerRatesSnapshot.Create(values, previous.Revision + 1, DateTimeOffset.UtcNow,
            "atlantis-clear-gated-check", "test"));
        try
        {
            await run();
        }
        finally
        {
            ServerRates.Install(previous);
        }
    };

    public static (string Name, Func<Task> Run)[] WrapAtlantis((string Name, Func<Task> Run)[] checks) =>
        checks.Select(check => check.Name.Contains("Atlantis", StringComparison.Ordinal) &&
                check.Name != AtlantisTimedWaveChecks.CheckName
            ? (check.Name, Wrap(check.Run))
            : check).ToArray();
}
