using System.Collections.Concurrent;
using Godswar.Server.Networking;

namespace Godswar.Server.Game;

/// <summary>
/// KILL-REPUTATION (W58, the admin pv2d o2): the Reputation a faction kill pays, offered to the death publisher so the
/// KILLER's copy of MSG_DEAD 10027 can carry it (wire 108 = the killer's own id, wire 112 = the gain). The client then
/// adds the gain to its Reputation row and prints its own "Defeat hostile faction's ... Obtain N Reputation points"
/// line (client RE: Development/prestige-display-2026-11-30/REPORT.md).
/// </summary>
/// <remarks>
/// The killer's handler computes the award when the death is credited (before the death packets go out) and offers it
/// here, keyed by the killer's session and the victim's character id. The publisher takes it while it builds that
/// recipient's 10027. Death paths that do not take it (periodic damage, which sends the 10027 before crediting) leave
/// it here; the killer's packet loop then takes it back and falls back to a text line plus an absolute refresh.
/// </remarks>
internal sealed class FactionKillLineAward(int amount)
{
    private const int Offered = 0;
    private const int Taken = 1;
    private const int Sent = 2;
    private const int Failed = 3;
    private int _state;
    private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Amount { get; } = amount;

    /// <summary>Completes (true = sent) once the publisher that took the offer has sent or failed its 10027.</summary>
    public Task<bool> Completion => _completion.Task;

    /// <summary>The 10027 with the gain reached the killer's socket (the client adds the gain and prints the line).</summary>
    public bool WasSent => Volatile.Read(ref _state) == Sent;

    /// <summary>The publisher took it and is sending (or has sent) the 10027 with the gain: no second line.</summary>
    public bool WasTakenByPublisher => Volatile.Read(ref _state) is Taken or Sent;

    internal bool TryTake() => Interlocked.CompareExchange(ref _state, Taken, Offered) == Offered;

    internal void Complete(bool sent)
    {
        Volatile.Write(ref _state, sent ? Sent : Failed);
        _completion.TrySetResult(sent);
    }

    /// <summary>The killer's loop claims an offer no publisher took (then no 10027 will carry the gain).</summary>
    internal bool TryWithdraw()
    {
        if (!TryTake())
        {
            return false;
        }
        Complete(sent: false);
        return true;
    }
}

internal sealed partial class GameSessionRegistry
{
    private readonly ConcurrentDictionary<(ClientSession Killer, int VictimCharacterId), FactionKillLineAward>
        _factionKillLines = new();

    internal void OfferFactionKillLine(ClientSession killer, int victimCharacterId, FactionKillLineAward award) =>
        _factionKillLines[(killer, victimCharacterId)] = award;

    /// <summary>Takes the offer for this recipient / victim; the caller owns it afterwards (publisher or drain).</summary>
    internal bool TryTakeFactionKillLine(
        ClientSession recipient, int victimCharacterId, out FactionKillLineAward award)
    {
        award = null!;
        var key = (recipient, victimCharacterId);
        if (!_factionKillLines.TryGetValue(key, out var offered))
        {
            return false;
        }
        // The award's own state is the only arbiter between this publisher and the killer's loop.
        var taken = offered.TryTake();
        _factionKillLines.TryRemove(new KeyValuePair<(ClientSession, int), FactionKillLineAward>(key, offered));
        if (taken)
        {
            award = offered;
        }
        return taken;
    }

    /// <summary>The killer's own loop withdraws an offer no publisher took (returns true when it was still offered).</summary>
    internal bool TryWithdrawFactionKillLine(ClientSession killer, int victimCharacterId, FactionKillLineAward award)
    {
        var withdrawn = award.TryWithdraw();
        _factionKillLines.TryRemove(new KeyValuePair<(ClientSession, int), FactionKillLineAward>(
            (killer, victimCharacterId), award));
        return withdrawn;
    }
}
