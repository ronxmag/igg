using Godswar.Server.Networking;

namespace Godswar.Server.Game;

// O48: why an exact cast-start delivery could not be queued for a viewer, and what the server did about it (skipped the
// frame, or disconnected the viewer). Skips are counted and logged at most once per 10 s; every fail-closed disconnect is
// logged (it ends a session, so it is rare and always worth a line). Before O48 neither was logged.
internal enum CastStartEgressReason : byte
{
    None,
    VisibilityGateBusy,
    QueueHalfFull,
    QueueFull
}

internal readonly record struct CastStartEgressDiagnostic(
    CastStartEgressReason Reason,
    bool Skipped,
    int QueueItems,
    int QueueCapacityItems,
    long QueueBytes,
    long QueueCapacityBytes)
{
    public static CastStartEgressDiagnostic Skip(CastStartEgressReason reason, ClientSession session) =>
        Create(reason, skipped: true, session);

    public static CastStartEgressDiagnostic FailClosed(CastStartEgressReason reason, ClientSession session) =>
        Create(reason, skipped: false, session);

    private static CastStartEgressDiagnostic Create(CastStartEgressReason reason, bool skipped, ClientSession session)
    {
        var snapshot = session.ReliableEgressSnapshot;
        return new(reason, skipped, snapshot.CurrentItems, snapshot.CapacityItems, snapshot.CurrentBytes,
            snapshot.CapacityBytes);
    }
}

internal static class CastStartEgressDiagnostics
{
    private const long LogIntervalMilliseconds = 10_000;
    private static long _skippedTotal;
    private static long _skippedSinceLog;
    private static long _failClosedTotal;
    private static long _lastSkipLogTick = long.MinValue / 2;

    internal static long SkippedTotal => Interlocked.Read(ref _skippedTotal);

    internal static long FailClosedTotal => Interlocked.Read(ref _failClosedTotal);

    /// <summary>
    /// A cosmetic frame may use only the first half of the viewer's reliable queue (items and bytes), so the rest stays
    /// free for frames that must arrive.
    /// </summary>
    internal static bool HasCosmeticHeadroom(ClientSession session)
    {
        var snapshot = session.ReliableEgressSnapshot;
        return snapshot.WaitingProducers == 0 &&
               (long)snapshot.CurrentItems * 2 < snapshot.CapacityItems &&
               snapshot.CurrentBytes * 2 < snapshot.CapacityBytes;
    }

    internal static void Report(ClientSession viewer, string label, CastStartEgressDiagnostic diagnostic)
    {
        if (diagnostic.Reason == CastStartEgressReason.None)
        {
            return;
        }

        try
        {
            if (!diagnostic.Skipped)
            {
                var total = Interlocked.Increment(ref _failClosedTotal);
                Console.WriteLine(
                    $"[net] O48 cast-start fail-closed disconnect viewer={viewer.RemoteEndPoint} label={label} " +
                    $"reason={diagnostic.Reason} queue={diagnostic.QueueItems}/{diagnostic.QueueCapacityItems} items " +
                    $"{diagnostic.QueueBytes}/{diagnostic.QueueCapacityBytes} bytes total={total}");
                return;
            }

            var skipped = Interlocked.Increment(ref _skippedTotal);
            Interlocked.Increment(ref _skippedSinceLog);
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastSkipLogTick);
            if (now - last < LogIntervalMilliseconds ||
                Interlocked.CompareExchange(ref _lastSkipLogTick, now, last) != last)
            {
                return;
            }

            var since = Interlocked.Exchange(ref _skippedSinceLog, 0);
            Console.WriteLine(
                $"[net] O48 cast-start skipped for busy viewer (no disconnect) viewer={viewer.RemoteEndPoint} " +
                $"label={label} reason={diagnostic.Reason} queue={diagnostic.QueueItems}/{diagnostic.QueueCapacityItems} " +
                $"items {diagnostic.QueueBytes}/{diagnostic.QueueCapacityBytes} bytes skipped={since} in last window, " +
                $"total={skipped}");
        }
        catch
        {
            // Diagnostics only; never disturb delivery.
        }
    }
}
