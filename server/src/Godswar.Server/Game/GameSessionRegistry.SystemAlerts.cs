using Godswar.Server.Application.SystemAlerts;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

// IG2 System alerts: the delivery used ONLY when the admin stored a row (an existing alert moved to other channels) or switched
// on a new alert. With no rows nothing here runs: every existing sender keeps its own code path (see SystemAlerts.TryOverride).
internal sealed partial class GameSessionRegistry
{
    private readonly SystemAlertFloodGuard _systemAlertGuard = new();

    /// <summary>IG2: an existing alert the admin moved: the same text to the same recipients, in the channels he chose.</summary>
    /// <paramref name="allSessions"/>: the alert went to every session today (not only world-ready ones), so a moved
    /// copy reaches the same sessions (review round 1).
    internal Task<int> DeliverSystemAlertAsync(SystemAlertOverride alert, string text,
        Func<GameSessionContext, bool>? reaches, string label, CancellationToken cancellationToken, bool allSessions = false) =>
        DeliverSystemAlertAsync(alert,
            (allSessions ? _sessions.Values.ToArray() : SnapshotWorldReadySessions()).Where(c => reaches is null || reaches(c)).ToArray(),
            _ => text, label, cancellationToken);

    /// <summary>IG2: per-recipient text (e.g. event openings worded per faction); a null text skips that recipient.</summary>
    /// <para>Board and chat copies go only to in-world (world-ready) sessions, as today's board and chat lines do; only the
    /// centre pop-up follows the recipient list as given (review round 2).</para>
    /// <para><paramref name="admitExact"/>: today's sender admits each frame without waiting (TryAdmitExact) and a
    /// bystander with a full queue just misses this cosmetic line (Atlantis); the moved copy does the same.</para>
    internal async Task<int> DeliverSystemAlertAsync(SystemAlertOverride alert, IReadOnlyList<GameSessionContext> recipients,
        Func<GameSessionContext, string?> textFor, string label, CancellationToken cancellationToken, bool admitExact = false)
    {
        if (!alert.Enabled)
        {
            Console.WriteLine($"[system-alerts] {alert.Id} switched off: not sent");
            return 0;
        }
        var delivered = 0;
        var centrePackets = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (var context in recipients)
        {
            var raw = textFor(context);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var sent = false;
            if (alert.Sends(SystemAlertChannels.Centre))
            {
                if (!centrePackets.TryGetValue(raw, out var packet))
                    centrePackets[raw] = packet = BuildSystemAlertCentre(raw, alert.Colour);
                if (packet is not null)
                {
                    try
                    {
                        if (admitExact) sent |= AdmitSystemAlertFrames(context.Session, [packet]);
                        else
                        {
                            await context.Session.SendAsync(packet, cancellationToken, label);
                            sent = true;
                        }
                    }
                    catch (Exception error) when (error is ObjectDisposedException or IOException or InvalidOperationException)
                    {
                        // A closing session must not stop the alert for the rest.
                    }
                }
            }
            var plain = SystemAlerts.Plain(raw, BoardText.MaxText);
            if (plain.Length == 0 || !context.WorldReady)
            {
                if (sent) delivered++;
                continue;
            }
            if (alert.Sends(SystemAlertChannels.Board))
                sent |= admitExact
                    ? AdmitSystemAlertBoardLine(context.Session, plain)
                    : await SendBoardToAsync(context.Session, 'M', plain, cancellationToken);
            if (alert.Sends(SystemAlertChannels.Chat))
                sent |= admitExact
                    ? AdmitSystemAlertFrames(context.Session,
                        [PacketBuilder.ChatMessage(context.ObjectId, ServerMessageRouting.WorldChatWord, plain)])
                    : await SendChatLineAsync(context, plain, label + "Chat", cancellationToken);
            if (sent) delivered++;
        }
        Console.WriteLine($"[system-alerts] {alert.Id} channels={string.Join('+', alert.Channels)} delivered={delivered}");
        return delivered;
    }

    /// <summary>Admits frames without waiting; a full queue skips them (the write is observed like today's Atlantis line).</summary>
    private static bool AdmitSystemAlertFrames(Networking.ClientSession session, IReadOnlyList<ReadOnlyMemory<byte>> frames)
    {
        var admitted = frames.Count == 1
            ? session.TryAdmitExact(frames[0], out var write)
            : session.TryAdmitExactBatch(frames, out write);
        if (!admitted) return false;
        _ = ObserveSystemAlertWriteAsync(session, write);
        return true;
    }

    private static async Task ObserveSystemAlertWriteAsync(Networking.ClientSession session, Task write)
    {
        try { await write; }
        catch (Exception) { session.Disconnect(); }
    }

    /// <summary>The board line of <see cref="SendBoardToAsync"/>, admitted without waiting (held while an NPC form may be open).</summary>
    private bool AdmitSystemAlertBoardLine(Networking.ClientSession session, string text)
    {
        var now = DateTimeOffset.UtcNow;
        var stamped = BoardClock.Stamp(text, now);
        try
        {
            if (!IsBoardCapable(session))
                return AdmitSystemAlertFrames(session, [PacketBuilder.PersonalGameLog(BoardText.Clip(stamped))]);
            if (TryHoldBoardLine(session, 'M', stamped, now)) return true;
            var frames = BoardText.Wrap(stamped)
                .SelectMany(line => GameClientHandler.BuildGmPanelTextFrames('M' + line, BoardWindowId))
                .Select(static frame => (ReadOnlyMemory<byte>)frame).ToArray();
            return AdmitSystemAlertFrames(session, frames);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static byte[]? BuildSystemAlertCentre(string text, string colour)
    {
        try
        {
            return colour switch
            {
                "red" => PacketBuilder.CenteredRedAnnouncement(SystemAlerts.Plain(text, PacketBuilder.CenteredRedAnnouncementMaximumTextLength)),
                "green" => PacketBuilder.CenteredGreenAnnouncement(SystemAlerts.Plain(text, PacketBuilder.CenteredRedAnnouncementMaximumTextLength)),
                // Yellow keeps the alert's own markup (e.g. Medusa's crimson title) when it fits the frame.
                _ => text.Length <= PacketBuilder.CenteredAnnouncementMaximumTextLength && text.All(static c => c <= sbyte.MaxValue)
                    ? PacketBuilder.CenteredAnnouncement(text)
                    : PacketBuilder.CenteredAnnouncement(SystemAlerts.Plain(text, PacketBuilder.CenteredAnnouncementMaximumTextLength))
            };
        }
        catch (ArgumentException error)
        {
            Console.WriteLine($"[system-alerts] pop-up skipped: {error.Message}");
            return null;
        }
    }

    /// <summary>
    /// IG2: a new alert's event (a drop picked up, a forge, ...). Callers check <see cref="SystemAlerts.HookOn"/> before
    /// building the event, so a switched-off hook costs one set lookup. The flood guard limits new alerts realm-wide.
    /// </summary>
    internal async Task RaiseSystemAlertAsync(SystemAlertEvent alertEvent, CancellationToken cancellationToken)
    {
        foreach (var (definition, setting) in SystemAlerts.Matching(alertEvent).ToArray())
        {
            var text = SystemAlerts.Render(setting.Template ?? definition.DefaultTemplate, alertEvent, SystemAlertMapName(alertEvent.MapId));
            if (text.Length == 0) continue;
            if (!AdmitSystemAlert(text, DateTimeOffset.UtcNow))
            {
                Console.WriteLine($"[system-alerts] {definition.Id} held back by the flood guard: {text}");
                continue;
            }
            var filters = SystemAlerts.EffectiveFilters(definition, setting);
            Func<GameSessionContext, bool>? reaches = filters.Recipients switch
            {
                "faction" => context => context.Character.Camp == alertEvent.Camp,
                "map" => context => context.Character.CurrentMap == alertEvent.MapId,
                _ => null
            };
            var channels = setting.Channels ?? definition.DefaultChannels;
            await DeliverSystemAlertAsync(new SystemAlertOverride(definition.Id, true, channels, setting.Colour ?? definition.Colour),
                text, reaches, "SystemAlert", cancellationToken);
        }
    }

    /// <summary>Realm-wide flood guard (the admin's 'new_alert_limits' row, else 6 a minute and no repeat within 60 s).</summary>
    internal bool AdmitSystemAlert(string text, DateTimeOffset now)
    {
        var limits = SystemAlerts.Current.Limits;
        return _systemAlertGuard.Admit(text, now, limits?.PerMinute ?? SystemAlerts.DefaultPerMinute,
            limits?.RepeatSeconds ?? SystemAlerts.DefaultRepeatSeconds);
    }

    internal static string SystemAlertMapName(short mapId)
    {
        foreach (var region in SystemAlertMapRegions)
            if (Godswar.Server.Application.Finalise2.TreasureMapPlaces.ServerMapIdForRegion(region) == mapId)
                return Godswar.Server.Application.Finalise2.TreasureMapPlaces.RegionName(region);
        return $"map {mapId}";
    }

    private static readonly short[] SystemAlertMapRegions = [0, 1, 2, 3, 4, 50, 51, 52, 53, 54, 100, 101, 102, 103, 104, 152];
}
