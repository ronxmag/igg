using Godswar.Server.Application.Rates;

namespace Godswar.Server.Game;

/// <summary>
/// MAXLVL-MSG (the admin 2026-11-28, ex1b o1): at level 200 a monster kill pays no EXP and no Talent EXP
/// (MonsterRewardCatalog.Resolve), and the client showed nothing. The server now writes one plain line,
/// "Max level: no EXP gained", in the lower-right info window (the same SendInfoLineAsync channel as the kill and
/// bag gain lines; Other tab). Only for a kill that would have paid EXP below the cap: inside the level gap and not a
/// no-EXP summon; for a party member, only one near the kill (the share candidates). At most one line per player every
/// 10 seconds, so AoE farming does not fill the chat. Hot switch exp.show_max_level_message (1 = on, the default;
/// 0 = nothing, as before).
/// </summary>
internal sealed partial class GameClientHandler
{
    internal const string MaxLevelNoExperienceText = "Max level: no EXP gained";
    internal const long MaxLevelNoticeIntervalMilliseconds = 10_000;

    // Environment.TickCount64 of the last line; long.MinValue = never sent on this connection.
    private long _lastMaxLevelNoticeTicks = long.MinValue;

    private async Task SendMaxLevelNoExperienceNoticeAsync(string source, CancellationToken token)
    {
        if (ServerRates.Current.Absolute(ServerRateKeys.ShowMaxLevelMessage) != 1) return;

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastMaxLevelNoticeTicks);
        if (last != long.MinValue && now - last < MaxLevelNoticeIntervalMilliseconds) return;
        if (Interlocked.CompareExchange(ref _lastMaxLevelNoticeTicks, now, last) != last) return;

        Console.WriteLine($"[max-level] notice character={_character?.Name ?? "(none)"} source={source}");
        await SendInfoLineAsync(MaxLevelNoExperienceText, InfoTabOther, token);
    }
}
