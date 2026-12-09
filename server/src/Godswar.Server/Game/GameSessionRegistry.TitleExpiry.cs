using Godswar.Server.Application.Characters;
using Godswar.Server.Networking;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameSessionRegistry
{
    /// <summary>
    /// TITLE-EXPIRY: one shared sweep (on the battlefield 30 s clock) for every timed title, then the online players
    /// whose timed titles changed get a fresh title list: an ended title leaves the list, a worn one comes off for
    /// them and everyone near them, and new or renewed titles show their new time left.
    /// </summary>
    internal async Task SweepTimedTitlesAsync(ITitleExpiryStore store, DateTimeOffset now, int battlefieldDays,
        CancellationToken cancellationToken)
    {
        int[] online;
        lock (_gate)
        {
            online = _sessions.Values.Where(static c => c.WorldReady).Select(static c => c.CharacterId).Distinct()
                .ToArray();
        }

        var sweep = await store.SweepTimedTitlesAsync(now, battlefieldDays, online, cancellationToken);
        var writes = new List<(ClientSession Session, Task Completion)>();
        int refreshed;
        lock (_gate)
        {
            refreshed = ApplyTimedTitles(sweep, online.ToHashSet(), writes);
        }

        foreach (var write in writes)
        {
            try { await write.Completion; }
            catch (Exception) { write.Session.Disconnect(); }
        }

        if (sweep.Stamped + sweep.Expired.Count + refreshed > 0)
        {
            Console.WriteLine(
                $"[title-expiry] stamped={sweep.Stamped} expired={sweep.Expired.Count} " +
                $"({string.Join(',', sweep.Expired.Select(static e => $"{e.CharacterId}:{e.TitleId}"))}) " +
                $"online-refreshed={refreshed}");
        }
    }

    // Caller holds _gate. Only characters that were online when the sweep read the database are touched (a session
    // that became ready since has fresher dates from its own login read).
    private int ApplyTimedTitles(TitleExpirySweep sweep, IReadOnlySet<int> online,
        List<(ClientSession Session, Task Completion)> writes)
    {
        var timedByCharacter = sweep.OnlineTimed
            .GroupBy(static t => t.CharacterId)
            .ToDictionary(static g => g.Key, static g => (IReadOnlyDictionary<uint, DateTimeOffset>)
                g.ToDictionary(static t => t.TitleId, static t => t.ExpiresAt));
        var expiredByCharacter = sweep.Expired
            .GroupBy(static e => e.CharacterId)
            .ToDictionary(static g => g.Key, static g => g.Select(static e => e.TitleId).ToHashSet());
        IReadOnlyDictionary<uint, DateTimeOffset> none = new Dictionary<uint, DateTimeOffset>();

        var refreshed = 0;
        foreach (var current in _sessions.Values.ToArray())
        {
            if (!online.Contains(current.CharacterId) || !current.WorldReady ||
                !IsCurrentAccountSession(current.AccountId, current.Session, current.Ownership)) continue;
            var character = current.Character;
            var id = current.CharacterId;
            var timed = timedByCharacter.GetValueOrDefault(id) ?? none;
            // Gone: deleted this tick, or timed in memory but no longer timed in the database (a tick this session
            // missed), and not held any other way.
            var candidates = new HashSet<uint>(expiredByCharacter.GetValueOrDefault(id) ?? []);
            candidates.UnionWith(character.TitleExpiresAt.Keys.Where(t => !timed.ContainsKey(t)));
            var removed = candidates
                .Where(t => character.OwnedTitleIds.Contains(t) && !sweep.OnlineEntitled.Contains((id, t)))
                .Order().ToArray();
            var room = CharacterSnapshotLimits.OwnedTitleCount - (character.OwnedTitleIds.Length - removed.Length);
            // A title won while online that its own path did not publish (Troy, Lelantine round clock), if it fits.
            var added = timed.Keys.Where(t => !character.OwnedTitleIds.Contains(t)).Order().Take(Math.Max(0, room))
                .ToArray();
            var shown = timed.Where(pair => character.OwnedTitleIds.Contains(pair.Key) || added.Contains(pair.Key))
                .ToDictionary(static pair => pair.Key, static pair => pair.Value);
            if (removed.Length == 0 && added.Length == 0 && SameExpiries(character.TitleExpiresAt, shown)) continue;

            foreach (var titleId in removed) character.RemoveOwnedTitle(titleId);
            foreach (var titleId in added) character.AddOwnedTitle(titleId);
            character.TitleExpiresAt = shown;
            // The delete trigger already cleared a worn ended title in the database; do the same here and show
            // it to everyone near the player.
            var cleared = character.SelectedTitleId != 0 && removed.Contains(character.SelectedTitleId);
            if (cleared) character.SelectedTitleId = 0;
            AdmitTitleSelectionPackets(current, publishToObservers: cleared, writes);
            refreshed++;
            Console.WriteLine(
                $"[title-expiry] online refresh character={id} removed=[{string.Join(',', removed)}] " +
                $"added=[{string.Join(',', added)}] timed={shown.Count} worn-cleared={cleared}");
        }

        return refreshed;
    }

    private static bool SameExpiries(IReadOnlyDictionary<uint, DateTimeOffset> left,
        IReadOnlyDictionary<uint, DateTimeOffset> right) =>
        left.Count == right.Count &&
        left.All(pair => right.TryGetValue(pair.Key, out var other) && other == pair.Value);
}
