using System.Buffers.Binary;
using System.Text.RegularExpressions;
using Godswar.Server.State;
using Godswar.Server.Packets;
using Npgsql;

namespace Godswar.Server.ProtocolChecks;

internal static class CharacterNameChecks
{
    public const string ProtocolName = "Character name rejection uses native registered-name prompt";
    public const string DatabaseName = "PostgreSQL active names reject collisions without numbering and release deleted names";
    public const string SoftDeleteName = "SOFTDEL-NAMES soft-deleted accounts release names; create and lookups use the same predicate";
    internal const string ActiveNamePredicate = "lifecycle_state = 'active' AND name_released_at IS NULL";

    // SOFTDEL-NAMES (252): the durable create's ON CONFLICT clause must imply the index predicate exactly, or PostgreSQL
    // refuses every durable create ("no unique or exclusion constraint matching the ON CONFLICT specification"); the
    // by-name lookups must skip a soft-deleted account's characters, which no longer hold their names.
    public static Task RunSoftDeleteSourceAsync()
    {
        var migration = PostgresSchemaMigrationCatalog.All.Single(m => m.Id == "20261125_252_soft_deleted_account_names");
        Check.True(Regex.IsMatch(migration.Sql, @"ON public\.character_base \(lower\(name\)\)\s+WHERE " + Regex.Escape(ActiveNamePredicate) + ";"),
            "252 rebuilds ux_character_base_active_name_ci with the released-name predicate");
        Check.True(migration.Sql.Contains("CREATE UNIQUE INDEX ux_character_base_active_name_ci", StringComparison.Ordinal),
            "252 keeps the index name the create path maps to CharacterNameUnavailableException");
        Check.True(migration.Sql.Contains("ADD COLUMN IF NOT EXISTS name_released_at", StringComparison.Ordinal)
            && migration.Sql.Contains("LIKE '%name_released_at%'", StringComparison.Ordinal), "252 is guarded and idempotent");
        var root = FindServerRoot();
        string Src(string rel) => File.ReadAllText(Path.Combine(root, "src", "Godswar.Server", rel.Replace('/', Path.DirectorySeparatorChar)));
        Check.True(Src("Infrastructure/Characters/PostgresCharacterLifecycleCommandExecutor.Create.cs")
                .Contains("ON CONFLICT (lower(name)) WHERE " + ActiveNamePredicate + " DO NOTHING", StringComparison.Ordinal),
            "durable create infers the narrowed partial index");
        Check.True(Src("Infrastructure/Relations/RelationStore.cs").Contains("AND name_released_at IS NULL", StringComparison.Ordinal),
            "friend lookup by name finds the name's current holder");
        Check.True(Src("Infrastructure/Guilds/PostgresGuildStore.Applications.cs").Contains("character.name_released_at IS NULL", StringComparison.Ordinal),
            "guild applicant lookup by name skips released names");
        Check.True(Src("Infrastructure/Operators/PostgresOperatorStore.cs").Contains("c.name_released_at IS NULL", StringComparison.Ordinal),
            "GM character lookup by name skips released names");
        return Task.CompletedTask;
    }

    private static string FindServerRoot()
    {
        foreach (var seed in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var d = new DirectoryInfo(seed); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "GodswarServer.sln"))) return d.FullName;
        throw new DirectoryNotFoundException("GodswarServer.sln not found above the check's directory");
    }

    public static Task RunProtocolAsync()
    {
        var packet = PacketBuilder.CreateRoleNameUnavailable();
        Check.Equal(12, packet.Length, "native creation result size retained");
        Check.Equal((ushort)10164, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(2)), "native login-operation result opcode");
        Check.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(8)), "verified client result5 maps to NameRegistered prompt");
        Check.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(PacketBuilder.CreateRoleSuccess().AsSpan(8)), "success response unchanged");
        return Task.CompletedTask;
    }
    public static async Task RunDatabaseAsync()
    {
        var connection = Environment.GetEnvironmentVariable("GODSWAR_TEST_POSTGRES_CONNECTION_STRING");
        if (string.IsNullOrEmpty(connection)) throw new CheckSkippedException("Disposable PostgreSQL connection not configured");
        await using var source = NpgsqlDataSource.Create(connection);
        await using (var guard = source.CreateCommand("SELECT current_database()"))
            Check.True(Regex.IsMatch((string)(await guard.ExecuteScalarAsync())!, "^godswar_b12_[a-z0-9_]+$"), "name checks refuse every non-B12 database");
        await new PostgresSchemaMigrationRunner(source).InitializeGodswarSchemaAsync();
        await using var store = new PostgresGameStore(connection);
        await store.EnsureSeedDataAsync();
        var token = Guid.NewGuid().ToString("N")[..12];
        var accounts = new List<GameAccount>();
        for (var i = 0; i < 6; i++) accounts.Add(await store.LoginOrCreateAccountAsync($"b12names{token}{i}", string.Empty));
        var name = "Name" + Guid.NewGuid().ToString("N")[..28];
        GameCharacter Intent(string value) => new() { Name = value, Profession = 0, Camp = GameDefaults.SpartaCamp };
        var first = await store.CreateCharacterAsync(accounts[0].Id, Intent(name));
        var duplicate = Intent(name.ToUpperInvariant());
        try { await store.CreateCharacterAsync(accounts[1].Id, duplicate); throw new InvalidOperationException("Duplicate accepted"); }
        catch (CharacterNameUnavailableException) { }
        Check.Equal(name.ToUpperInvariant(), duplicate.Name, "32-character collision never gets truncated suffix or random replacement");
        await using (var count = source.CreateCommand("SELECT count(*) FROM character_base WHERE account_id=@account"))
        {
            count.Parameters.AddWithValue("account", accounts[1].Id);
            Check.Equal(0L, (long)(await count.ExecuteScalarAsync())!, "failed collision creates no character");
        }
        Check.True(await store.DeleteCharacterAsync(accounts[0].Id, name), "fixture character retires through normal lifecycle");
        await using (var retire = source.CreateCommand("UPDATE accounts SET status=1 WHERE id=@account"))
        { retire.Parameters.AddWithValue("account", accounts[0].Id); await retire.ExecuteNonQueryAsync(); }
        var reused = await store.CreateCharacterAsync(accounts[1].Id, Intent(name));
        Check.Equal(name, reused.Name, "retired account/deleted character does not reserve the original name");
        try
        {
            await using var restore = source.CreateCommand("UPDATE character_base SET lifecycle_state='active',deleted_at=NULL,restore_until=NULL,purge_after=NULL WHERE id=@id");
            restore.Parameters.AddWithValue("id", first.Id);await restore.ExecuteNonQueryAsync();
            throw new InvalidOperationException("Restore stole reused name");
        }
        catch (PostgresException error) when (error.SqlState==PostgresErrorCodes.UniqueViolation) { }
        var bannedName = "Ban" + token;
        await store.CreateCharacterAsync(accounts[2].Id, Intent(bannedName));
        await using (var ban = source.CreateCommand("UPDATE accounts SET status=1 WHERE id=@account"))
        { ban.Parameters.AddWithValue("account", accounts[2].Id);await ban.ExecuteNonQueryAsync(); }
        try { await store.CreateCharacterAsync(accounts[3].Id, Intent(bannedName));throw new InvalidOperationException("Banned active name stolen"); }
        catch (CharacterNameUnavailableException) { }
        // SOFTDEL-NAMES (252): the editor's soft delete (status 2 + name_released_at) frees the name for a new character;
        // clearing the mark again (account Restore without a rename) is refused by the index while the name is reused.
        await using (var soft = source.CreateCommand(
            "UPDATE accounts SET status=2 WHERE id=@account; UPDATE character_base SET name_released_at=now() WHERE account_id=@account AND lifecycle_state='active'"))
        { soft.Parameters.AddWithValue("account", accounts[2].Id); await soft.ExecuteNonQueryAsync(); }
        var taken = await store.CreateCharacterAsync(accounts[3].Id, Intent(bannedName.ToLowerInvariant()));
        Check.Equal(bannedName.ToLowerInvariant(), taken.Name, "a soft-deleted account's character name is free for a new character");
        try
        {
            await using var unrelease = source.CreateCommand("UPDATE character_base SET name_released_at=NULL WHERE account_id=@account");
            unrelease.Parameters.AddWithValue("account", accounts[2].Id); await unrelease.ExecuteNonQueryAsync();
            throw new InvalidOperationException("Account restore reclaimed a reused name");
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation) { }
        var raceName="Race"+token;
        async Task<bool> Race(int account)
        {
            try {var created=await store.CreateCharacterAsync(account,Intent(raceName));Check.Equal(raceName,created.Name,"race winner retains requested name");return true;}
            catch(CharacterNameUnavailableException){return false;}
        }
        var race=await Task.WhenAll(Race(accounts[4].Id),Race(accounts[5].Id));
        Check.Equal(1,race.Count(v=>v),"simultaneous requests produce one exact name and one rejection, never a numbered second character");
    }
}
