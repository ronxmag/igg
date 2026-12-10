using System.Buffers.Binary;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// TITLE-EXPIRY: when a timed title ends for an online player the sweep refreshes their title list at once; a worn
// title comes off for them and for observers in the same world instance; a renewal only refreshes the time left.
internal static partial class InstanceCallerHandlerChecks
{
    public const string TitleExpiryRefreshCheckName =
        "Timed title expiry refreshes an online player's title list and clears a worn title for observers (TITLE-EXPIRY)";

    public static async Task RunTitleExpiryRefreshAsync()
    {
        Godswar.Server.Application.Rates.ServerRates.ResetToDefaults();
        await using var fixture = await CreateAtlantisOpalFixtureAsync(null, null, partySize: 3);
        await PrepareAtlantisDepartureAsync(fixture);
        var leader = fixture.Leader;
        var sameWorld = fixture.Followers[0];
        var otherWorld = fixture.Followers[1];
        Check.True(leader.Registry.TryTransferMap(otherWorld.Session, 205, 0, 136f, -150f) &&
            leader.Registry.TryMarkWorldReady(otherWorld.Session, new Dictionary<uint, long>(), out _),
            "expiry fixture has a ready observer in another world instance");
        await FlushAtlantisDepartureAsync(otherWorld.Session);
        var id = leader.Character.Id;
        var now = DateTimeOffset.UtcNow;
        leader.Character.OwnedTitleIds = [5112, 5123, 5150];
        leader.Character.SelectedTitleId = 5123;
        leader.Character.TitleExpiresAt = new Dictionary<uint, DateTimeOffset>
            { [5112] = now.AddDays(3), [5123] = now.AddSeconds(-1) };
        var revision = leader.Character.MedusaRewardRevision;

        // 1. Troy 5123 (worn) ends.
        var store = new ScriptedTitleExpiryStore
        {
            Next = new TitleExpirySweep(0, [(id, 5123u)], new HashSet<(int, uint)>(),
                [new TimedTitleGrant(id, 5112, now.AddDays(3))])
        };
        var before = leader.ReadPackets().Count;
        var sameBefore = sameWorld.Transport.ReadLegacyPackets().Count;
        var otherBefore = otherWorld.Transport.ReadLegacyPackets().Count;
        await leader.Registry.SweepTimedTitlesAsync(store, now, 7, CancellationToken.None);
        Check.True(store.Online.Contains(id), "the sweep asks for the online characters' timed titles");
        Check.True(leader.Character.OwnedTitleIds.SequenceEqual([5112u, 5150u]) && leader.Character.SelectedTitleId == 0 &&
            leader.Character.TitleExpiresAt.Count == 1 && leader.Character.MedusaRewardRevision == revision,
            "the ended title leaves the list, the worn title comes off, the reward revision is untouched");
        var self = leader.ReadPackets().Skip(before).Where(IsTitleSelectionPacket).ToArray();
        Check.True(self.Length == 2 && ReadOpcode(self[0]) == Opcodes.DesignationInfo &&
            BinaryPrimitives.ReadUInt32LittleEndian(self[0].AsSpan(4)) == 0 &&
            BinaryPrimitives.ReadInt32LittleEndian(self[0].AsSpan(8)) == 2 &&
            self[0][12 + 5] == 2 && self[0][24 + 5] == 1 && ReadSelectedDisplay(self[1]) == 0,
            "the player gets a fresh 10196 (5112 timed, 5150 permanent, nothing worn) and 10199 with no title");
        var observer = sameWorld.Transport.ReadLegacyPackets().Skip(sameBefore).ToArray();
        Check.True(observer.Count(IsTitleDisplayPacket) == 1 && ReadSelectedDisplay(observer.Single(IsTitleDisplayPacket)) == 0 &&
            observer.All(packet => ReadOpcode(packet) != Opcodes.DesignationInfo),
            "an observer in the same instance sees the title come off");
        Check.True(!otherWorld.Transport.ReadLegacyPackets().Skip(otherBefore).Any(IsTitleSelectionPacket),
            "nothing goes to another world instance");

        // 2. Nothing changed: nothing sent.
        before = leader.ReadPackets().Count;
        store.Next = new TitleExpirySweep(0, [], new HashSet<(int, uint)>(), [new TimedTitleGrant(id, 5112, now.AddDays(3))]);
        await leader.Registry.SweepTimedTitlesAsync(store, now, 7, CancellationToken.None);
        Check.True(!leader.ReadPackets().Skip(before).Any(IsTitleSelectionPacket), "an unchanged tick sends nothing");

        // 3. A renewal (new win) refreshes only the player's own list; a non-worn change publishes nothing to observers.
        leader.Character.SelectedTitleId = 5112;
        before = leader.ReadPackets().Count;
        sameBefore = sameWorld.Transport.ReadLegacyPackets().Count;
        store.Next = new TitleExpirySweep(0, [], new HashSet<(int, uint)>(), [new TimedTitleGrant(id, 5112, now.AddDays(7))]);
        await leader.Registry.SweepTimedTitlesAsync(store, now, 7, CancellationToken.None);
        self = leader.ReadPackets().Skip(before).Where(IsTitleSelectionPacket).ToArray();
        Check.True(self.Length == 2 && leader.Character.SelectedTitleId == 5112 &&
            leader.Character.TitleExpiresAt[5112] == now.AddDays(7) &&
            BinaryPrimitives.ReadInt32LittleEndian(self[0].AsSpan(12 + 8)) >= 10079,
            "renew-on-win: the time left goes back to 7 days and the worn title stays");
        Check.True(!sameWorld.Transport.ReadLegacyPackets().Skip(sameBefore).Any(IsTitleSelectionPacket),
            "a renewal is not published to observers");

        // 4. An ended grant that is still held another way stays.
        store.Next = new TitleExpirySweep(0, [(id, 5112u)], new HashSet<(int, uint)> { (id, 5112u) }, []);
        await leader.Registry.SweepTimedTitlesAsync(store, now, 7, CancellationToken.None);
        Check.True(leader.Character.OwnedTitleIds.Contains(5112u) && leader.Character.SelectedTitleId == 5112 &&
            leader.Character.TitleExpiresAt.Count == 0,
            "a title still held through another table is kept (now permanent)");

        // 5. A tick this session missed: the title is timed in memory, gone from the database and not held otherwise.
        leader.Character.OwnedTitleIds = [5112, 5150];
        leader.Character.SelectedTitleId = 5112;
        leader.Character.TitleExpiresAt = new Dictionary<uint, DateTimeOffset> { [5112] = now.AddMinutes(-5) };
        store.Next = new TitleExpirySweep(0, [], new HashSet<(int, uint)> { (id, 5150u) }, []);
        await leader.Registry.SweepTimedTitlesAsync(store, now, 7, CancellationToken.None);
        Check.True(leader.Character.OwnedTitleIds.SequenceEqual([5150u]) && leader.Character.SelectedTitleId == 0,
            "an expiry a session missed is applied on the next tick (not left as a permanent title)");

        // 6. At the 128-title cap a timed title that cannot fit is not retried every tick.
        leader.Character.OwnedTitleIds = Enumerable.Range(1, 128).Select(static t => (uint)t).ToArray();
        leader.Character.TitleExpiresAt = new Dictionary<uint, DateTimeOffset>();
        store.Next = new TitleExpirySweep(0, [], new HashSet<(int, uint)>(), [new TimedTitleGrant(id, 5112, now.AddDays(7))]);
        await leader.Registry.SweepTimedTitlesAsync(store, now, 7, CancellationToken.None);
        before = leader.ReadPackets().Count;
        await leader.Registry.SweepTimedTitlesAsync(store, now, 7, CancellationToken.None);
        Check.True(leader.Character.OwnedTitleIds.Length == 128 && !leader.ReadPackets().Skip(before).Any(IsTitleSelectionPacket),
            "a full title list is not refreshed again and again");
    }

    private sealed class ScriptedTitleExpiryStore : ITitleExpiryStore
    {
        public required TitleExpirySweep Next { get; set; }
        public int[] Online { get; private set; } = [];

        public Task<TitleExpirySweep> SweepTimedTitlesAsync(DateTimeOffset now, int battlefieldDays,
            IReadOnlyCollection<int> onlineCharacterIds, CancellationToken cancellationToken = default)
        {
            Online = onlineCharacterIds.ToArray();
            return Task.FromResult(Next);
        }

        public Task<IReadOnlyDictionary<uint, DateTimeOffset>> ReadTimedTitlesAsync(int characterId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<uint, DateTimeOffset>>(new Dictionary<uint, DateTimeOffset>());
    }
}
