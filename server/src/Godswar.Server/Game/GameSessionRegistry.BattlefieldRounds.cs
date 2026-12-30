using Godswar.Server.Application.Rates;
using Godswar.Server.Application.Titles;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameSessionRegistry
{
    private static readonly TimeSpan BattlefieldRoundTickInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The Pindus / Ni Mini settlement clock: every finished round is settled (winner, ranks, what each participant
    /// is owed) and battlefield titles past their days are removed. Like the farm clock it is deliberately not a
    /// critical task: a failure is logged and the next tick tries again.
    /// </summary>
    public async Task RunBattlefieldRoundsAsync(IBattlefieldRoundStore store, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(BattlefieldRoundTickInterval);
        try
        {
            do
            {
                var shared = false;
                try
                {
                    var days = (int)Math.Clamp(
                        ServerRates.Current.Absolute(ServerRateKeys.BattlefieldTitleDays), 0, 3650);
                    // TITLE-EXPIRY: while title.shared_expiry is on the shared sweep below removes battlefield titles
                    // (by their stamped end date) and tells online players; the old granted_at delete is skipped.
                    shared = TitleExpiryPolicy.IsEnabled;
                    var now = DateTimeOffset.UtcNow;
                    var tick = await store.AdvanceBattlefieldRoundsAsync(now, shared ? 0 : days, cancellationToken);
                    if (tick.PindusRoundOver)
                    {
                        await SendPindusRoundOverAsync(cancellationToken);
                    }

                    if (tick.Settled + tick.TitlesExpired > 0)
                    {
                        Console.WriteLine(
                            $"[battlefield] round clock settled={tick.Settled} rewarded={tick.Rewarded} " +
                            $"titles-expired={tick.TitlesExpired}");
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Console.Error.WriteLine($"[battlefield] round clock tick failed: {error.Message}");
                }

                if (shared && store is ITitleExpiryStore titles)
                {
                    try
                    {
                        await SweepTimedTitlesAsync(titles, DateTimeOffset.UtcNow, TitleExpiryPolicy.BattlefieldDays(),
                            cancellationToken);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        Console.Error.WriteLine($"[title-expiry] sweep failed: {error.Message}");
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task SendPindusRoundOverAsync(CancellationToken cancellationToken)
    {
        var returned = 0;
        foreach (var context in SnapshotWorldReadySessions())
        {
            if (context.MapId != PindusReturningHelperProtocol.MapId)
            {
                continue;
            }

            try
            {
                var result = await RunOperatorActionAsync(
                    context.Session,
                    new PindusRoundOverAction(),
                    cancellationToken);
                if (result.StartsWith("moved", StringComparison.Ordinal))
                {
                    returned++;
                }
                else
                {
                    Console.WriteLine(
                        $"[battlefield] PindusRoundOver skipped character={context.CharacterName} result={result}");
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Console.Error.WriteLine(
                    $"[battlefield] PindusRoundOver failed character={context.CharacterName}: {error.Message}");
            }
        }

        Console.WriteLine($"[battlefield] PindusRoundOver returned={returned}");
    }
}
