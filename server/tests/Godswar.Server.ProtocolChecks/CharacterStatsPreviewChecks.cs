using System.Text.Json.Nodes;
using Godswar.Server.Application.Operators;
using Godswar.Server.Game;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// MONSTER-WORKBENCH (E2): POST /admin/character/stats-preview validates its body like /admin/character/stats, hands the
// build to the store's read-only preview, answers every stat key, turns a refused build into a 400 and writes nothing.
// (The SQL itself - rolled back, equal to the real stats in "same" mode, W23 exact in "build" mode - is gated on the rig by
// tools/monster-workbench/preview_parity.py and w23_vs_server.py.)
internal static class CharacterStatsPreviewChecks
{
    public const string CheckName = "Operator admin character stats preview validates, delegates read-only and writes nothing";

    private const int AccountId = 41;
    private const int CharacterId = 7001;

    public static async Task RunAsync()
    {
        var store = new PreviewStore();
        var registry = new GameSessionRegistry(store);
        var previous = OperatorControls.Store;
        OperatorControls.Store = new FindOnlyOperatorStore();
        try
        {
            foreach (var body in new[] { "{}", "{\"actor\":\"admin\"}", "{\"character\":\"Hero\"}", "[]", "not json" })
            {
                var preview = await Post(registry, GameSessionRegistry.CharacterStatsPreviewPath, body);
                var stats = await Post(registry, GameSessionRegistry.CharacterStatsPath, body);
                Check.Equal(400, preview.StatusCode, "bad preview body refused: " + body);
                Check.Equal(stats.Json, preview.Json, "same error as character/stats: " + body);
            }
            Check.Equal(404, (await Post(registry, GameSessionRegistry.CharacterStatsPreviewPath,
                "{\"actor\":\"admin\",\"character\":\"Nobody\",\"mode\":\"build\"}")).StatusCode, "missing base character is 404");

            var ok = await Post(registry, GameSessionRegistry.CharacterStatsPreviewPath,
                "{\"actor\":\"admin\",\"character\":\"hero\",\"mode\":\"build\",\"level\":150,\"equipment_columns\":[\"slot_index\",\"prop_id\"],\"equipment\":[[3,2100]]}");
            Check.Equal(200, ok.StatusCode, "a build is answered");
            var json = JsonNode.Parse(ok.Json)!.AsObject();
            Check.True(json["ok"]!.GetValue<bool>() && json["mode"]!.GetValue<string>() == "build", "ok and mode");
            Check.Equal(23456, json["stats"]!["maxHp"]!.GetValue<int>(), "the store's preview numbers are returned");
            Check.True(json["stats"]!.AsObject().ContainsKey("physicalFlatAbsorption") && json["stats"]!.AsObject().ContainsKey("basicAttackIntervalMilliseconds"),
                "the keys the editor reads are present");
            Check.Equal(150, store.LastBuild!["level"]!.GetValue<int>(), "the body reaches the store as the build");
            Check.True((store.LastAccount, store.LastCharacter) == (AccountId, CharacterId), "the base character's ids reach the store");

            var refused = await Post(registry, GameSessionRegistry.CharacterStatsPreviewPath,
                "{\"actor\":\"admin\",\"character\":\"hero\",\"mode\":\"sideways\"}");
            Check.Equal(400, refused.StatusCode, "a build the store refuses is a 400");
            Check.True(refused.Json.Contains("preview refused"), "the refusal says why");
            Check.Equal(0, store.OtherCalls, "only the preview reached the game store");
        }
        finally
        {
            OperatorControls.Store = previous;
        }
    }

    private static Task<OperatorAdminResponse> Post(GameSessionRegistry registry, string path, string body) =>
        registry.HandleOperatorAdminAsync(new OperatorAdminRequest("POST", path, System.Text.Encoding.UTF8.GetBytes(body)),
            null!, CancellationToken.None);

    private sealed class PreviewStore : GameStoreTestStub, ICharacterStatsSource
    {
        public int OtherCalls, LastAccount, LastCharacter;
        public JsonObject? LastBuild;

        public override Task<CharacterStats?> GetCharacterStatsAsync(int accountId, int characterId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref OtherCalls);
            return Task.FromResult<CharacterStats?>(null);
        }

        public Task<CharacterStats?> PreviewCharacterStatsAsync(int accountId, int characterId, JsonObject build, CancellationToken cancellationToken = default)
        {
            if (build["mode"]?.GetValue<string>() is not ("same" or "build")) throw new ArgumentException("mode must be same or build");
            (LastAccount, LastCharacter, LastBuild) = (accountId, characterId, build);
            return Task.FromResult<CharacterStats?>(new CharacterStats { CharacterId = characterId, AccountId = accountId, Name = "Hero", Level = 150, MaxHp = 23456 });
        }
    }

    private sealed class FindOnlyOperatorStore : IOperatorStore
    {
        public Task<OperatorCharacterRef?> FindCharacterAsync(string characterName, CancellationToken cancellationToken) =>
            Task.FromResult(string.Equals(characterName, "Hero", StringComparison.OrdinalIgnoreCase)
                ? new OperatorCharacterRef(AccountId, "hero-account", 0, CharacterId, "Hero", 0) : null);

        public Task<short> ReadAccountStatusAsync(int accountId, CancellationToken cancellationToken) => Task.FromResult((short)0);
        public Task<IReadOnlyList<OperatorBagItem>> ReadBagAsync(int characterId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<OperatorBagItem>>([]);
        public Task<bool> SetAccountStatusAsync(int accountId, short status, CancellationToken cancellationToken) => throw No();
        public Task<bool> SetMuteAsync(int characterId, int untilUnixSeconds, CancellationToken cancellationToken) => throw No();
        public Task<bool> MoveOfflineCharacterAsync(int characterId, byte mapId, float x, float z, CancellationToken cancellationToken) => throw No();
        public Task<OperatorItemResult> GrantItemAsync(int characterId, uint itemId, int quantity, short stackCap, short bound,
            CancellationToken cancellationToken, short quality = 1, short grade = 1) => throw No();
        public Task<OperatorItemResult> RemoveBagItemAsync(int characterId, short slot, CancellationToken cancellationToken) => throw No();
        public Task<OperatorItemResult> MoveBagItemAsync(int characterId, short fromSlot, short toSlot, CancellationToken cancellationToken) => throw No();
        public Task<OperatorItemResult> SetProgressionAsync(int characterId, short? level, long? experience, int? talentPoints,
            int? zodiacEnergy, CancellationToken cancellationToken) => throw No();
        public Task<OperatorItemResult> SetWalletAsync(int characterId, int? silver, int? gold, int? bindGold, CancellationToken cancellationToken) => throw No();
        public Task<OperatorItemResult> ApplyQuestChainAsync(int characterId, Godswar.Server.Domain.World.Content.QuestChainOperation operation,
            int level, Godswar.Server.Domain.World.Content.QuestChainScope scope, IReadOnlyList<uint> expected, CancellationToken cancellationToken) => throw No();
        public Task<OperatorItemResult> SetBagItemFieldAsync(int characterId, short slot, OperatorItemField field, int value, CancellationToken cancellationToken) => throw No();
        public Task<OperatorItemResult> DuplicateBagItemAsync(int characterId, short slot, CancellationToken cancellationToken) => throw No();
        public Task LogAsync(int actorAccountId, string actorCharacter, string command, string target, string detail, CancellationToken cancellationToken) => throw No();
        private static InvalidOperationException No() => new("the preview route must not write");
    }
}
