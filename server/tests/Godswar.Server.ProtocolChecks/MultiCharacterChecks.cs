using System.Buffers.Binary;
using Godswar.Server.Application.Characters;
using Godswar.Server.Application.Rates;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// MULTICHAR (the admin 26 Nov: "also allow multiple characters under one account").
internal static class MultiCharacterChecks
{
    public const string Name = "MULTICHAR role list layout, slot-limit rates, selected-character reads, migration 254";

    public static async Task RunAsync()
    {
        CheckRoleListLayout();
        CheckFullRoleList(); // ROLELIST-8
        CheckOnlineFlag(); // ROLELIST-ONLINE (ml7)
        CheckEnterDeleteReadBareName(); // W52: 10006 / 10004 still read the bare name
        CheckBuildHandoff(); // ROLELIST-8
        CheckRates();
        CheckMigration();
        CheckReplies();
        await CheckSelectedReaderAsync();
        CheckSourceContracts();
    }

    private static GameCharacter Character(int id, string name, byte level) => new()
    {
        Id = id,
        Name = name,
        Level = level,
        Camp = 1,
        Profession = 0,
        Gender = 1,
        Hair = 2,
        Face = 3,
        Faith = 0,
        Equipment = GameDefaults.DefaultEquipment(0) // 24 entries, like a fresh character
    };

    private static void CheckRoleListLayout()
    {
        var two = PacketBuilder.RoleList([Character(7, "Alpha", 10), Character(8, "Bravo", 20)], 4);
        Check.Equal(500, two.Length, "two characters fill the stock 500-byte MSG_ROLE_INFO");
        Check.Equal((ushort)500, BinaryPrimitives.ReadUInt16LittleEndian(two), "declared size");
        Check.Equal((ushort)10002, BinaryPrimitives.ReadUInt16LittleEndian(two.AsSpan(2)), "opcode 10002");
        Check.Equal((byte)2, two[4], "ucNum = 2");
        Check.Equal("Alpha", PacketText.ReadFixedAscii(two, 5, 32), "record 0 name @5");
        Check.Equal("Bravo", PacketText.ReadFixedAscii(two, 128, 32), "record 1 name @128 (not overwritten by record 0's equipment)");
        Check.Equal((byte)10, two[39], "record 0 level @39");
        Check.Equal((byte)20, two[162], "record 1 level @162");
        Check.Equal((byte)1, two[43], "record 0 zero faith normalised to 1 (as CharacterPreview)");
        // DefaultEquipment(0): slot 3 = 2100, slot 6 = 2900; entries 21..23 are not sent.
        Check.Equal(2100u, BinaryPrimitives.ReadUInt32LittleEndian(two.AsSpan(44 + 3 * 4)), "record 0 equip[3] @44");
        Check.Equal(2100u, BinaryPrimitives.ReadUInt32LittleEndian(two.AsSpan(168 + 3 * 4)), "record 1 equip[3] @168");
        Check.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(two.AsSpan(44 + 20 * 4)), "record 0 equip[20] = -1");
        Check.True(two.AsSpan(252).ToArray().All(b => b == 0), "records 2-3 empty");
        Check.Equal(252, PacketBuilder.RoleListNameOffset(2), "record 2 name @252");
        Check.Equal(376, PacketBuilder.RoleListNameOffset(3), "record 3 name @376");
        Check.Equal(416 + 21 * 4, 500, "record 3 equipment ends at 500");

        var many = Enumerable.Range(0, 20).Select(i => Character(100 + i, "Ch" + i, 1)).ToArray();
        var stock = PacketBuilder.RoleList(many, 4);
        Check.Equal(500, stock.Length, "the stock client never gets more than 4 records");
        Check.Equal((byte)4, stock[4], "ucNum capped at 4");
        var wide = PacketBuilder.RoleList(many, 16);
        Check.Equal(4 + 124 * 16, wide.Length, "16 records = 1988 bytes (one 2048-byte frame)");
        Check.Equal((byte)16, wide[4], "ucNum capped at 16");
        Check.Equal("Ch15", PacketText.ReadFixedAscii(wide, 4 + 124 * 15, 32), "record 15 name");
    }

    // ROLELIST-8: the patched client's 8-record frame is the stock 2.51 struct extended (Native, 26 Nov).
    private static void CheckFullRoleList()
    {
        var eight = Enumerable.Range(0, 8).Select(i => Character(200 + i, "Full" + i, (byte)(10 + i))).ToArray();
        var full = PacketBuilder.RoleListFull(eight, 8);
        Check.Equal(996, full.Length, "8 records: 4 + 124 x 8 = 996 bytes");
        Check.Equal((ushort)996, BinaryPrimitives.ReadUInt16LittleEndian(full), "declared size 996");
        Check.Equal((ushort)10002, BinaryPrimitives.ReadUInt16LittleEndian(full.AsSpan(2)), "opcode 10002");
        Check.Equal((byte)8, full[4], "ucNum 8");
        for (var k = 0; k < 8; k++)
        {
            var name = k == 0 ? 5 : 4 + 124 * k;
            Check.Equal(name, PacketBuilder.RoleListNameOffset(k), $"record {k} uses the stock name offset");
            Check.Equal("Full" + k, PacketText.ReadFixedAscii(full, name, 32), $"record {k} name @ stock offset {name}");
            Check.Equal((byte)(10 + k), full[name + 32 + 2], $"record {k} level @ name + 34");
            Check.Equal(2100u, BinaryPrimitives.ReadUInt32LittleEndian(full.AsSpan(44 + 124 * k + 3 * 4)), $"record {k} equip[3] @ 44 + 124k");
            if (k > 0)
            {
                Check.Equal((byte)0, full[43 + 124 * k], $"record {k} pad byte @ 43 + 124k (before the equipment)");
            }
        }

        var six = PacketBuilder.RoleListFull(eight.Take(6).ToArray(), 8);
        Check.Equal(996, six.Length, "6 characters in an 8-record frame: still 996 bytes");
        Check.Equal((byte)6, six[4], "ucNum 6");
        Check.True(six.AsSpan(4 + 124 * 6).ToArray().All(b => b == 0), "records 6 and 7 empty");

        var stock = PacketBuilder.RoleList(eight, 4);
        Check.Equal(500, stock.Length, "the stock frame is 500 bytes (2.51 struct)");
        Check.True(stock.AsSpan(0, 500).SequenceEqual(PacketBuilder.RoleListFull(eight.Take(4).ToArray(), 4)),
            "with 4 records the full builder gives exactly the stock 500-byte frame");
        Check.True(full.AsSpan(5, 495).SequenceEqual(stock.AsSpan(5, 495)),
            "records 0-3 of the 8-record frame are byte-identical to the stock frame");
    }

    // ROLELIST-ONLINE (the admin ml7): name byte 31 = 1 for a character in another window; the name itself reads the same.
    private static void CheckOnlineFlag()
    {
        var eight = Enumerable.Range(0, 8).Select(i => Character(300 + i, "On" + i, 50)).ToArray();
        var online = new HashSet<int> { 300, 303, 306 };
        foreach (var (frame, n) in new[] { (PacketBuilder.RoleListFull(eight, 8, online), 8), (PacketBuilder.RoleList(eight, 4, online), 4) })
        {
            for (var k = 0; k < n; k++)
            {
                var name = PacketBuilder.RoleListNameOffset(k);
                Check.Equal(online.Contains(300 + k) ? (byte)1 : (byte)0, frame[name + 31], $"record {k} online byte @ name + 31 ({n} records)");
                Check.Equal("On" + k, PacketText.ReadFixedAscii(frame, name, 32), $"record {k} name unchanged by the flag");
            }
        }

        var plain = PacketBuilder.RoleListFull(eight, 8);
        var flagged = PacketBuilder.RoleListFull(eight, 8, online);
        var differ = Enumerable.Range(0, plain.Length).Where(i => plain[i] != flagged[i]).ToArray();
        Check.Equal(3, differ.Length, "only the 3 flag bytes differ");
        var longName = Character(400, new string('L', 31), 50);
        Check.Equal((byte)'L', PacketBuilder.RoleListFull([longName], 8, new HashSet<int> { 400 })[5 + 30], "a 31-character name is never overwritten");
    }

    private static void CheckBuildHandoff()
    {
        Godswar.Server.Networking.LegacyGameLoginHandoff.ClearForTests();
        const string remote = "10.0.0.7:5555";
        Godswar.Server.Networking.LegacyGameLoginHandoff.RememberClientBuild(
            91, 1, remote, 4108044, TimeSpan.FromSeconds(120), nowMs: 1_000);
        Check.Equal(0L, (long)(Godswar.Server.Networking.LegacyGameLoginHandoff.TakeClientBuild(91, 2, remote, nowMs: 2_000) ?? 0),
            "another realm does not see the build");
        Check.Equal(4108044L, (long)(Godswar.Server.Networking.LegacyGameLoginHandoff.TakeClientBuild(91, 1, "10.0.0.7:6000", nowMs: 2_000) ?? 0),
            "the game session from the same address gets the login build");
        Check.Equal(0L, (long)(Godswar.Server.Networking.LegacyGameLoginHandoff.TakeClientBuild(91, 1, remote, nowMs: 2_000) ?? 0),
            "used up once taken");
        Godswar.Server.Networking.LegacyGameLoginHandoff.RememberClientBuild(
            91, 1, remote, 4108044, TimeSpan.FromSeconds(120), nowMs: 1_000);
        Check.Equal(0L, (long)(Godswar.Server.Networking.LegacyGameLoginHandoff.TakeClientBuild(91, 1, remote, nowMs: 200_000) ?? 0),
            "expired with the handoff");
        Godswar.Server.Networking.LegacyGameLoginHandoff.RememberClientBuild(
            91, 1, remote, 4108044, TimeSpan.FromSeconds(120), nowMs: 1_000);
        Godswar.Server.Networking.LegacyGameLoginHandoff.RememberClientBuild(
            91, 1, remote, null, TimeSpan.FromSeconds(120), nowMs: 1_500);
        Check.Equal(0L, (long)(Godswar.Server.Networking.LegacyGameLoginHandoff.TakeClientBuild(91, 1, remote, nowMs: 2_000) ?? 0),
            "a later login without a build clears the earlier build");
        Godswar.Server.Networking.LegacyGameLoginHandoff.RememberClientBuild(
            91, 1, remote, 4108044, TimeSpan.FromSeconds(120), nowMs: 3_000);
        Godswar.Server.Networking.LegacyGameLoginHandoff.RememberClientBuild(
            91, 1, remote, 4108042, TimeSpan.FromMinutes(10), nowMs: 3_100, keepExisting: true);
        Check.Equal(4108044L, (long)(Godswar.Server.Networking.LegacyGameLoginHandoff.TakeClientBuild(91, 1, remote, nowMs: 3_200) ?? 0),
            "an old session's late reconnect-grace re-issue does not replace a newer login's build");
        Godswar.Server.Networking.LegacyGameLoginHandoff.RememberClientBuild(
            91, 1, remote, 4108044, TimeSpan.FromMinutes(10), nowMs: 4_000, keepExisting: true);
        Check.Equal(4108044L, (long)(Godswar.Server.Networking.LegacyGameLoginHandoff.TakeClientBuild(91, 1, remote, nowMs: 4_100) ?? 0),
            "the reconnect-grace re-issue records the build when nothing newer is there");
        Godswar.Server.Networking.LegacyGameLoginHandoff.ClearForTests();
    }

    private static void CheckRates()
    {
        try
        {
            Check.True(ServerRateCatalog.TryGet(CharacterSlotLimits.SlotsKey, out var slots) && slots.DefaultValue == 4m,
                "account.character_slots defaults to 4 (retail)");
            Check.True(ServerRateCatalog.TryGet(CharacterSlotLimits.ClientMaximumKey, out var client) && client.DefaultValue == 1m,
                "account.character_slots_client_max defaults to 1 (the live client's RoleNum=1)");
            ServerRates.ResetToDefaults();
            Check.Equal(1, CharacterSlotLimits.Effective, "defaults: one character per account, as before");
            Check.Equal(4, CharacterSlotLimits.ListRecordsFor(4108044), "rate off: every build gets the stock 4");
            Install(4m, 4m);
            Check.Equal(4, CharacterSlotLimits.Effective, "4 / 4 -> 4");
            Install(2m, 4m);
            Check.Equal(2, CharacterSlotLimits.Effective, "min(2, 4)");
            Install(16m, 3m);
            Check.Equal(3, CharacterSlotLimits.Effective, "min(16, 3)");
            Check.Equal(4, CharacterSlotLimits.ListRecordsFor(4108044), "rate off: still the stock 4 records");
            // ROLELIST-8: account.list_full_min_build gates the N-record frame (N = min(Effective, 8)).
            Install(16m, 16m, 4108044m);
            Check.Equal(8, CharacterSlotLimits.ListRecordsFor(4108044), "build = rate: 8 records (capped at 8)");
            Check.Equal(8, CharacterSlotLimits.ListRecordsFor(4108046), "newer build: 8 records");
            Check.Equal(4, CharacterSlotLimits.ListRecordsFor(4108042), "1.5.11 (4108042) keeps the stock 4");
            Check.Equal(4, CharacterSlotLimits.ListRecordsFor(null), "unknown build keeps the stock 4");
            Install(6m, 16m, 4108044m);
            Check.Equal(6, CharacterSlotLimits.ListRecordsFor(4108044), "N = min(Effective, 8) = 6");
            Install(4m, 16m, 4108044m);
            Check.Equal(4, CharacterSlotLimits.ListRecordsFor(4108044), "N <= 4: the stock frame for new builds too");
            Check.True(ServerRateCatalog.TryGet(CharacterSlotLimits.ListFullMinimumBuildKey, out var gate) && gate.DefaultValue == 0m,
                "account.list_full_min_build defaults to 0 (off)");
            Install(0m, 99m);
            Check.Equal(1, CharacterSlotLimits.Effective, "out-of-range values are clamped to 1..16");
        }
        finally
        {
            ServerRates.ResetToDefaults();
        }
    }

    private static void Install(decimal slots, decimal client, decimal listFullMinimumBuild = 0m) =>
        ServerRates.Install(ServerRatesSnapshot.Create(
            [
                KeyValuePair.Create(CharacterSlotLimits.SlotsKey, slots),
                KeyValuePair.Create(CharacterSlotLimits.ClientMaximumKey, client),
                KeyValuePair.Create(CharacterSlotLimits.ListFullMinimumBuildKey, listFullMinimumBuild)
            ],
            1,
            DateTimeOffset.UtcNow,
            "check",
            "test"));

    private static void CheckMigration()
    {
        var migration = PostgresSchemaMigrationCatalog.All.Single(m => m.Id == "20261126_254_multi_character_slots");
        Check.True(migration.Sql.Contains("CHECK (character_slot BETWEEN 0 AND 15)", StringComparison.Ordinal),
            "254 allows slots 0..15");
        Check.True(migration.Sql.Contains("DROP CONSTRAINT IF EXISTS ck_character_base_character_slot", StringComparison.Ordinal),
            "254 replaces the slot-0 check by name");
        var ids = PostgresSchemaMigrationCatalog.All.Select(m => m.Id).ToList();
        Check.Equal(ids.IndexOf("20261125_253_monster_template_percent") + 1, ids.IndexOf("20261126_254_multi_character_slots"),
            "254 follows 253 (W41: 255 NODELETE comes after it)");
    }

    private static void CheckReplies()
    {
        Check.Equal(
            "0c00b42713278d0b04000000",
            Convert.ToHexString(PacketBuilder.CreateRoleSlotsFull()).ToLowerInvariant(),
            "slots full = 10164 for 10003 with code 4 (OnlyOneRole)");
    }

    private static async Task CheckSelectedReaderAsync()
    {
        var inner = new RecordingReader();
        int? selected = null;
        var reader = new SelectedCharacterSnapshotReader(inner, () => selected);
        await reader.ReadAsync(5, RealmId.Tempest);
        Check.Equal("account:5", inner.Last, "no selection: the old account read");
        selected = 42;
        await reader.ReadAsync(5, RealmId.Tempest);
        Check.Equal("character:5:42", inner.Last, "with a selection: that character");
        await reader.ReadAsync(5);
        Check.Equal("character:5:42", inner.Last, "the Tempest overload follows the selection too");
    }

    private static void CheckSourceContracts()
    {
        var root = FindServerRoot();
        string Src(string rel) => File.ReadAllText(Path.Combine(root, "src", "Godswar.Server", rel.Replace('/', Path.DirectorySeparatorChar)));
        // W42 mc1: a fixed list in creation order (Register_time, then id), not last play and not slot.
        var roster = Src("State/PostgresGameStore.Characters.cs");
        Check.True(roster.Contains("ORDER BY \"Register_time\", id;", StringComparison.Ordinal) &&
                   !roster.Contains("zodiac_last_online_at", StringComparison.Ordinal),
            "mc1: the role list is in creation order");
        // W42 mc3: Holy Box daily EXP storage per character (migration 256).
        var m256 = PostgresSchemaMigrationCatalog.All.Single(m => m.Id == "20261126_256_holy_suit_storage_per_character");
        Check.True(m256.Sql.Contains("ADD COLUMN IF NOT EXISTS character_id", StringComparison.Ordinal) &&
                   m256.Sql.Contains("PRIMARY KEY (character_id, realm_id, usage_day)", StringComparison.Ordinal) &&
                   m256.Sql.Contains("WHERE usage.character_id IS NULL", StringComparison.Ordinal),
            "mc3: 256 adds character_id, backfills only unset rows and re-keys per character");
        var locking = Src("Infrastructure/Inventory/PostgresHolySuitCommandExecutor.Locking.cs");
        var mutation = Src("Infrastructure/Inventory/PostgresHolySuitCommandExecutor.Mutation.cs");
        var quota = Src("Infrastructure/Inventory/PostgresHolySuitCommandExecutor.Quota.cs");
        Check.True(locking.Contains("ON CONFLICT (character_id, realm_id, usage_day)", StringComparison.Ordinal) &&
                   locking.Contains("WHERE character_id = @characterId", StringComparison.Ordinal) &&
                   mutation.Contains("WHERE character_id = @characterId", StringComparison.Ordinal) &&
                   quota.Contains("ON usage.character_id = cb.id", StringComparison.Ordinal),
            "mc3: every Holy Box storage read and write is keyed by character");
        var entry = Src("Game/GameClientHandler.LoginWorldEntry.cs");
        Check.True(entry.Contains("_character is null ? PacketBuilder.BlankUser() : PacketBuilder.CharacterPreview(_character)", StringComparison.Ordinal),
            "zero or one character keeps the old BlankUser / CharacterPreview frames");
        Check.True(entry.Contains("if (HasCharacterChoice) // MULTICHAR", StringComparison.Ordinal),
            "the full role list only with two or more characters");
        var entering = entry.IndexOf("_characterEntryCommitted = true;", StringComparison.Ordinal);
        Check.True(entering > entry.IndexOf("if (!await EnsureCheckpointOwnershipAsync(cancellationToken))", StringComparison.Ordinal) &&
                   entering > 0,
            "entry is committed right after the checkpoint ownership claim");
        var multi = Src("Game/GameClientHandler.MultiCharacter.cs");
        Check.True(multi.Contains("if ((_characterEntryCommitted || !IsCharacterSelectionLifecyclePhase) && !sameAsInPlay)", StringComparison.Ordinal) &&
                   multi.Contains("_session.Disconnect();", StringComparison.Ordinal),
            "no character switch once entry began (forged 10006 ends the session)");
        Check.True(multi.Contains("_session.IsSecure ||", StringComparison.Ordinal),
            "secure transport and gateway sessions keep the single-character reads");
        Check.True(Src("Game/GameClientHandler.DurableCharacterLifecycle.cs")
                .Contains("if (slotLimit > 1 && _characterSnapshotLoaded && !_characterEntryCommitted &&", StringComparison.Ordinal),
            "a multi-slot create is only taken before entry, on the stock transport");
        Check.True(entry.Contains("(HasCharacterChoice && _characterEntryCommitted))", StringComparison.Ordinal),
            "no delete once entry began when the account has a choice of characters");
        Check.True(entry.Contains("_reconnectPreparedForCharacterId != _character.Id", StringComparison.Ordinal) &&
                   Src("Game/GameClientHandler.InstanceReconnectRecovery.cs")
                       .Contains("_reconnectPreparedForCharacterId = _character?.Id;", StringComparison.Ordinal),
            "instance-reconnect recovery is prepared for the character that actually enters");
        Check.True(Src("Game/GameClientHandler.CharacterRefresh.cs")
                .Contains("_reconnectPreparedForCharacterId = null;", StringComparison.Ordinal) &&
            entry.Contains("if (enterPacket is not null && // not a revival re-entry", StringComparison.Ordinal),
            "installing another character forgets the prepared recovery (A -> B -> A); a revival never re-prepares");
        Check.True(Src("Game/GameClientHandler.CharacterRefresh.cs").Contains("_reconnectRecoveryStale = true;", StringComparison.Ordinal) &&
                   entry.Contains("_reconnectRecoveryStale))", StringComparison.Ordinal),
            "a dropped recovery is cleared and re-prepared for the entering character at any slot limit");
        var create = Src("State/PostgresGameStore.Characters.Persistence.cs");
        Check.True(create.Contains("throw new CharacterSlotOccupiedException();", StringComparison.Ordinal) &&
                   create.Contains("throw new CharacterSlotsFullException(used.Count, limit);", StringComparison.Ordinal),
            "create: limit 1 keeps the old occupied-slot error, above 1 the slots-full refusal");
        Check.True(!Src("State/PostgresGameStore.CharacterLifecycle.cs").Contains("character.character_slot = @characterSlot", StringComparison.Ordinal),
            "delete by name in any slot");
    }

    private static string FindServerRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "GodswarServer.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("server root not found");
    }

    private sealed class RecordingReader : ICharacterSnapshotReader
    {
        public string Last { get; private set; } = "";

        public Task<CharacterAccountSnapshot> ReadAsync(int accountId, CancellationToken cancellationToken = default) =>
            ReadAsync(accountId, RealmId.Tempest, cancellationToken);

        public Task<CharacterAccountSnapshot> ReadAsync(int accountId, RealmId realmId, CancellationToken cancellationToken = default)
        {
            Last = "account:" + accountId;
            return Task.FromResult(Empty(accountId));
        }

        public Task<CharacterAccountSnapshot> ReadCharacterAsync(int accountId, RealmId realmId, int characterId, CancellationToken cancellationToken = default)
        {
            Last = "character:" + accountId + ":" + characterId;
            return Task.FromResult(Empty(accountId));
        }

        private static CharacterAccountSnapshot Empty(int accountId) =>
            new(CharacterSnapshotContractVersions.Current, accountId, "t", DateTimeOffset.UtcNow,
                CharacterSlotPolicy.SingleCharacterV1, null);
    }

    // W52 (ml7): 10006 (enter) and 10004 (delete) read the name as a C string, so a client that echoes the list record's
    // 32-byte name field verbatim (online byte included) still resolves to the bare name, also for a 30-character name.
    private static void CheckEnterDeleteReadBareName()
    {
        foreach (var name in new[] { "Heroii", new string('Z', 30) })
        {
            var field = new byte[32];
            System.Text.Encoding.ASCII.GetBytes(name).CopyTo(field, 0);
            field[31] = 1;
            Check.Equal(name, PacketText.ReadFixedAscii(field.Concat(new byte[64]).ToArray(), 0, 32), $"10006 reads a {name.Length}-char name with the online byte set");
            Check.Equal(name, PacketText.ReadFixedAscii(new byte[32].Concat(field).ToArray(), 32, 32), $"10004 reads a {name.Length}-char name with the online byte set");
        }

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "Godswar.Server", "Game"))) root = root.Parent;
        var game = Path.Combine(root?.FullName ?? throw new DirectoryNotFoundException("server root"), "src", "Godswar.Server", "Game");
        Check.True(File.ReadAllText(Path.Combine(game, "GameClientHandler.MultiCharacter.cs")).Contains("PacketText.ReadFixedAscii(packet.Payload, 0, 32)", StringComparison.Ordinal) &&
                   File.ReadAllText(Path.Combine(game, "GameClientHandler.LoginWorldEntry.cs")).Contains("PacketText.ReadFixedAscii(packet.Payload, 32, 32)", StringComparison.Ordinal),
            "10006 and 10004 still read the name with the C-string reader");
    }
}
