using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godswar.Server.Application.Operators;
using Godswar.Server.Game;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// CHAR-STATS: POST /admin/character/stats is advertised, validates its body, writes nothing, and its stats/computed
// objects carry a key for every CharacterStats property (so a new stat cannot be silently missing).
internal static class CharacterStatsAdminChecks
{
    public const string CheckName = "Operator admin character stats route is read-only and covers every CharacterStats field";

    private const int AccountId = 41;
    private const int CharacterId = 7001;

    public static async Task RunAsync()
    {
        var store = new StatsStore();
        var registry = new GameSessionRegistry(store);
        var previous = OperatorControls.Store;
        var operatorStore = new ReadOnlyOperatorStore();
        OperatorControls.Store = operatorStore;
        try
        {
            // (a) advertised in capabilities.
            var capabilities = await registry.HandleOperatorAdminAsync(
                new OperatorAdminRequest("GET", "/admin/capabilities", []), null!, CancellationToken.None);
            Check.Equal(200, capabilities.StatusCode, "capabilities GET");
            using (var doc = JsonDocument.Parse(capabilities.Json))
            {
                Check.True(doc.RootElement.GetProperty("endpoints").EnumerateArray().Any(endpoint =>
                        endpoint.GetProperty("path").GetString() == GameSessionRegistry.CharacterStatsPath &&
                        endpoint.GetProperty("method").GetString() == "POST"),
                    "capabilities list POST /admin/character/stats");
            }

            // (b) a bad body is refused exactly like /admin/buff/inspect.
            foreach (var body in new[] { "{}", "{\"actor\":\"admin\"}", "{\"character\":\"Hero\"}",
                         "{\"actor\":\"" + new string('a', 65) + "\",\"character\":\"Hero\"}", "[]", "not json" })
            {
                var stats = await Post(registry, GameSessionRegistry.CharacterStatsPath, body);
                var inspect = await Post(registry, "/admin/buff/inspect", body);
                Check.Equal(400, stats.StatusCode, "bad body refused: " + body);
                Check.Equal(inspect.StatusCode, stats.StatusCode, "same status as buff/inspect: " + body);
                Check.Equal(inspect.Json, stats.Json, "same error as buff/inspect: " + body);
            }

            // 404 shape for a missing character.
            var missing = await Post(registry, GameSessionRegistry.CharacterStatsPath,
                "{\"actor\":\"admin\",\"character\":\"Nobody\"}");
            Check.Equal(404, missing.StatusCode, "missing character is 404");
            var missingJson = JsonNode.Parse(missing.Json)!.AsObject();
            Check.True(missingJson["ok"]!.GetValue<bool>() == false &&
                missingJson["error"]!.GetValue<string>() == "not_found" &&
                missingJson["message"]!.GetValue<string>().Length > 0, "404 body is ok:false, not_found, message");

            // Offline: computed values.
            var response = await Post(registry, GameSessionRegistry.CharacterStatsPath,
                "{\"actor\":\"admin\",\"character\":\"hero\"}");
            Check.Equal(200, response.StatusCode, "offline character answered");
            if (Environment.GetEnvironmentVariable("GODSWAR_DUMP_CHARACTER_STATS") is { Length: > 0 } dumpPath)
                await File.WriteAllTextAsync(dumpPath, response.Json);
            var json = JsonNode.Parse(response.Json)!.AsObject();
            Check.True(json["ok"]!.GetValue<bool>(), "ok true");
            Check.True(!json["online"]!.GetValue<bool>(), "offline reported");
            Check.Equal("computed", json["source"]!.GetValue<string>(), "offline source is computed");
            var character = json["character"]!.AsObject();
            Check.Equal(CharacterId, character["id"]!.GetValue<int>(), "character id");
            Check.Equal(AccountId, character["accountId"]!.GetValue<int>(), "account id");
            Check.Equal("Hero", character["name"]!.GetValue<string>(), "character name");
            Check.Equal(57, character["level"]!.GetValue<int>(), "level");
            Check.Equal(3, character["profession"]!.GetValue<int>(), "profession");
            Check.Equal(12345, json["stats"]!["maxHp"]!.GetValue<int>(), "maxHp from the server calculation");
            Check.Equal(json["computed"]!.ToJsonString(), json["stats"]!.ToJsonString(), "offline stats = computed");

            // (c) key coverage by reflection: every CharacterStats property is in character{} or in stats/computed.
            var expected = typeof(CharacterStats).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => !GameSessionRegistry.CharacterStatsIdentityProperties.Contains(property.Name))
                .Select(property => JsonNamingPolicy.CamelCase.ConvertName(property.Name))
                .ToHashSet(StringComparer.Ordinal);
            Check.True(expected.Count > 40, "CharacterStats has its stat properties");
            foreach (var section in new[] { "stats", "computed" })
            {
                var keys = json[section]!.AsObject().Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
                Check.True(keys.SetEquals(expected),
                    $"{section} keys = every CharacterStats stat property (missing: " +
                    $"{string.Join(",", expected.Except(keys))}; extra: {string.Join(",", keys.Except(expected))})");
            }
            foreach (var identity in GameSessionRegistry.CharacterStatsIdentityProperties)
            {
                Check.True(typeof(CharacterStats).GetProperty(identity) is not null, "identity property exists: " + identity);
            }
            Check.Equal(1.7, Math.Round(json["stats"]!["basicAttackRange"]!.GetValue<double>(), 3), "float stat kept as a number");

            // Live merge: the session's character values win for HP/MP; every key is still present.
            var live = new GameCharacter { Id = CharacterId, AccountId = AccountId, Name = "Hero", Level = 58, Profession = 3 };
            live.CalculatedStats = Sample();
            live.MaxHp = 15000;
            live.CurrentHp = 14000;
            live.MaxMp = 900;
            live.CurrentMp = 800;
            var liveJson = GameSessionRegistry.BuildCharacterStatsJson(Sample(), live, online: true);
            Check.Equal("live", liveJson["source"]!.GetValue<string>(), "online source is live");
            Check.True(liveJson["online"]!.GetValue<bool>(), "online reported");
            Check.Equal(15000, liveJson["stats"]!["maxHp"]!.GetValue<int>(), "live max HP (elemental passives) used");
            Check.Equal(14000, liveJson["stats"]!["currentHp"]!.GetValue<int>(), "live current HP used");
            Check.Equal(12345, liveJson["computed"]!["maxHp"]!.GetValue<int>(), "computed keeps the offline max HP");
            Check.Equal(58, liveJson["character"]!["level"]!.GetValue<int>(), "live level");
            Check.True(liveJson["stats"]!.AsObject().Select(pair => pair.Key).ToHashSet().SetEquals(expected),
                "live stats keys = every CharacterStats stat property");

            // A session without hydrated CalculatedStats takes the computed base, not zeros.
            var unhydrated = new GameCharacter { Id = CharacterId, AccountId = AccountId, Name = "Hero", Level = 57, Profession = 3 };
            var unhydratedJson = GameSessionRegistry.BuildCharacterStatsJson(Sample(), unhydrated, online: true);
            Check.Equal(900, unhydratedJson["stats"]!["physicalAttack"]!.GetValue<int>(), "unhydrated live stats use the computed base");
            Check.Equal(42, unhydratedJson["stats"]!["weaponScore"]!.GetValue<int>(), "unhydrated live weapon score from computed");

            // Writes nothing.
            Check.Equal(0, operatorStore.Writes, "no operator store write or operator_log row");
            Check.Equal(0, store.UnexpectedCalls, "only the stats read reached the game store");
        }
        finally
        {
            OperatorControls.Store = previous;
        }
    }

    private static Task<OperatorAdminResponse> Post(GameSessionRegistry registry, string path, string body) =>
        registry.HandleOperatorAdminAsync(new OperatorAdminRequest("POST", path, System.Text.Encoding.UTF8.GetBytes(body)),
            null!, CancellationToken.None);

    private static CharacterStats Sample() => new()
    {
        CharacterId = CharacterId,
        AccountId = AccountId,
        Name = "Hero",
        Profession = 3,
        Level = 57,
        MaxHp = 12345,
        MaxMp = 678,
        CurrentHp = 12000,
        CurrentMp = 600,
        PhysicalAttack = 900,
        PhysicalDefense = 800,
        MagicAttack = 700,
        MagicDefense = 600,
        Hit = 500,
        Dodge = 400,
        Critical = 300,
        CriticalResistance = 200,
        WeaponScore = 42,
        WeaponRank = 5
    };

    private sealed class StatsStore : GameStoreTestStub, ICharacterStatsSource
    {
        public int UnexpectedCalls;

        public override Task<CharacterStats?> GetCharacterStatsAsync(
            int accountId, int characterId, CancellationToken cancellationToken = default) =>
            Task.FromResult(accountId == AccountId && characterId == CharacterId ? Sample() : null);
    }

    private sealed class ReadOnlyOperatorStore : IOperatorStore
    {
        public int Writes;

        public Task<OperatorCharacterRef?> FindCharacterAsync(string characterName, CancellationToken cancellationToken) =>
            Task.FromResult(string.Equals(characterName, "Hero", StringComparison.OrdinalIgnoreCase)
                ? new OperatorCharacterRef(AccountId, "hero-account", 0, CharacterId, "Hero", 0)
                : null);

        public Task<short> ReadAccountStatusAsync(int accountId, CancellationToken cancellationToken) => Task.FromResult((short)0);
        public Task<IReadOnlyList<OperatorBagItem>> ReadBagAsync(int characterId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OperatorBagItem>>([]);
        public Task<bool> SetAccountStatusAsync(int accountId, short status, CancellationToken cancellationToken) => Write<bool>();
        public Task<bool> SetMuteAsync(int characterId, int untilUnixSeconds, CancellationToken cancellationToken) => Write<bool>();
        public Task<bool> MoveOfflineCharacterAsync(int characterId, byte mapId, float x, float z, CancellationToken cancellationToken) => Write<bool>();
        public Task<OperatorItemResult> GrantItemAsync(int characterId, uint itemId, int quantity, short stackCap, short bound,
            CancellationToken cancellationToken, short quality = 1, short grade = 1) => Write<OperatorItemResult>();
        public Task<OperatorItemResult> RemoveBagItemAsync(int characterId, short slot, CancellationToken cancellationToken) => Write<OperatorItemResult>();
        public Task<OperatorItemResult> MoveBagItemAsync(int characterId, short fromSlot, short toSlot, CancellationToken cancellationToken) => Write<OperatorItemResult>();
        public Task<OperatorItemResult> SetProgressionAsync(int characterId, short? level, long? experience, int? talentPoints,
            int? zodiacEnergy, CancellationToken cancellationToken) => Write<OperatorItemResult>();
        public Task<OperatorItemResult> SetWalletAsync(int characterId, int? silver, int? gold, int? bindGold,
            CancellationToken cancellationToken) => Write<OperatorItemResult>();
        public Task<OperatorItemResult> ApplyQuestChainAsync(int characterId, Godswar.Server.Domain.World.Content.QuestChainOperation operation,
            int level, Godswar.Server.Domain.World.Content.QuestChainScope scope, IReadOnlyList<uint> expected,
            CancellationToken cancellationToken) => Write<OperatorItemResult>();
        public Task<OperatorItemResult> SetBagItemFieldAsync(int characterId, short slot, OperatorItemField field, int value,
            CancellationToken cancellationToken) => Write<OperatorItemResult>();
        public Task<OperatorItemResult> DuplicateBagItemAsync(int characterId, short slot, CancellationToken cancellationToken) => Write<OperatorItemResult>();
        public Task LogAsync(int actorAccountId, string actorCharacter, string command, string target, string detail,
            CancellationToken cancellationToken) => Write<bool>();

        private Task<T> Write<T>()
        {
            Interlocked.Increment(ref Writes);
            throw new InvalidOperationException("the character stats route must not write");
        }
    }
}
