using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godswar.Server.Application.Operators;
using Godswar.Server.State;

namespace Godswar.Server.Game;

// CHAR-STATS (2026-11-25): POST /admin/character/stats - a character's full calculated stats for the editor, so the
// editor never copies the formula. READ-ONLY: no database write, no operator_log row, no session change.
//   computed = PostgresGameStore.GetCharacterStatsAsync (the server's own offline calculation, always included).
//   stats    = for a world-ready online character, the live values: CharacterStats.FromCharacter (the base the
//              session holds + guild altar bonus + Medusa title, what combat reads) with the live HP/MP ceilings
//              and current HP/MP (elemental passives, altar MP). Runtime buff deltas are NOT folded in: reading them
//              goes through the status evaluator, which rewrites session state. Offline: stats = computed.
internal sealed partial class GameSessionRegistry
{
    internal const string CharacterStatsPath = "/admin/character/stats";

    /// <summary>CharacterStats properties that go in "character", not in "stats"/"computed".</summary>
    internal static readonly IReadOnlySet<string> CharacterStatsIdentityProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(CharacterStats.CharacterId),
        nameof(CharacterStats.AccountId),
        nameof(CharacterStats.Name),
        nameof(CharacterStats.Profession),
        nameof(CharacterStats.Level)
    };

    private static readonly PropertyInfo[] CharacterStatsValueProperties = typeof(CharacterStats)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(property => property.CanRead && property.GetIndexParameters().Length == 0 &&
            !CharacterStatsIdentityProperties.Contains(property.Name))
        .OrderBy(property => property.MetadataToken)
        .ToArray();

    private async Task<OperatorAdminResponse> HandleCharacterStatsAsync(
        string actor, string name, CancellationToken cancellationToken)
    {
        var operatorStore = OperatorControls.Store;
        if (operatorStore is null)
        {
            return Error(503, "operator store unavailable");
        }
        if (_store is not ICharacterStatsSource statsSource)
        {
            return Error(503, "character stats unavailable");
        }

        var found = await operatorStore.FindCharacterAsync(name, cancellationToken);
        var computed = found is null
            ? null
            : await statsSource.GetCharacterStatsAsync(found.AccountId, found.CharacterId, cancellationToken);
        if (found is null || computed is null)
        {
            return new(404, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "not_found",
                ["message"] = $"no active character named '{name}'"
            }.ToJsonString());
        }

        var online = FindOnlineCharacter(found.CharacterName);
        var live = online is not null && online.Character.Id == found.CharacterId ? online.Character : null;
        var json = BuildCharacterStatsJson(computed, live, live is not null || IsCharacterConnected(found.CharacterName));
        Console.WriteLine($"[admin] {CharacterStatsPath} actor={actor} character={name} status=200 source={(live is null ? "computed" : "live")}");
        return new(200, json.ToJsonString());
    }

    internal const string CharacterStatsPreviewPath = "/admin/character/stats-preview";

    // MONSTER-WORKBENCH: body {actor, character (the base whose rows are copied), mode "same"|"build", level?, profession?,
    // talents?: [[id, rank]], equipment?: [{slot_index, prop_id, item_quality, item_grade, attribute1..5, attribute_level1..5,
    // holy_socket...}]}. Nothing is written: the store rolls its transaction back.
    private async Task<OperatorAdminResponse> HandleCharacterStatsPreviewAsync(
        string actor, string name, JsonObject body, CancellationToken cancellationToken)
    {
        var operatorStore = OperatorControls.Store;
        if (operatorStore is null) return Error(503, "operator store unavailable");
        if (_store is not ICharacterStatsSource statsSource) return Error(503, "character stats unavailable");
        var found = await operatorStore.FindCharacterAsync(name, cancellationToken);
        if (found is null) return new(404, new JsonObject { ["ok"] = false, ["error"] = "not_found", ["message"] = $"no active character named '{name}'" }.ToJsonString());
        CharacterStats? computed;
        try
        {
            computed = await statsSource.PreviewCharacterStatsAsync(found.AccountId, found.CharacterId, body, cancellationToken);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException or Npgsql.PostgresException)
        {
            return Error(400, "preview refused: " + error.Message);
        }
        if (computed is null) return Error(404, "the build has no character row");
        var json = new JsonObject { ["ok"] = true, ["mode"] = body["mode"]?.GetValue<string>() ?? "build", ["stats"] = CharacterStatsToJson(computed) };
        Console.WriteLine($"[admin] {CharacterStatsPreviewPath} actor={actor} base={name} mode={json["mode"]} status=200");
        return new(200, json.ToJsonString());
    }

    /// <summary>The response body; live = the world-ready session's character, or null for computed values.</summary>
    internal static JsonObject BuildCharacterStatsJson(CharacterStats computed, GameCharacter? live, bool online)
    {
        ArgumentNullException.ThrowIfNull(computed);
        var computedJson = CharacterStatsToJson(computed);
        JsonObject statsJson;
        if (live is null)
        {
            statsJson = CharacterStatsToJson(computed);
        }
        else
        {
            // Not hydrated yet: the database calculation is the base, never FromCharacterBase's vitals-only zeros.
            statsJson = CharacterStatsToJson(CharacterStats.FromCharacter(live, live.CalculatedStats ?? computed));
            lock (live.VitalsSync)
            {
                statsJson[CamelCase(nameof(CharacterStats.MaxHp))] = live.MaxHp;
                statsJson[CamelCase(nameof(CharacterStats.MaxMp))] = live.MaxMp;
                statsJson[CamelCase(nameof(CharacterStats.CurrentHp))] = live.CurrentHp;
                statsJson[CamelCase(nameof(CharacterStats.CurrentMp))] = live.CurrentMp;
            }
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["character"] = new JsonObject
            {
                ["id"] = computed.CharacterId,
                ["accountId"] = computed.AccountId,
                ["name"] = live?.Name is { Length: > 0 } liveName ? liveName : computed.Name,
                ["level"] = live?.Level ?? computed.Level,
                ["profession"] = (int)(live?.Profession ?? computed.Profession)
            },
            ["online"] = online,
            ["source"] = live is null ? "computed" : "live",
            ["stats"] = statsJson,
            ["computed"] = computedJson
        };
    }

    internal static JsonObject CharacterStatsToJson(CharacterStats stats)
    {
        var json = new JsonObject();
        foreach (var property in CharacterStatsValueProperties)
        {
            json[CamelCase(property.Name)] = property.GetValue(stats) switch
            {
                int value => JsonValue.Create(value),
                short value => JsonValue.Create((int)value),
                byte value => JsonValue.Create((int)value),
                long value => JsonValue.Create(value),
                float value => JsonValue.Create(value),
                double value => JsonValue.Create(value),
                bool value => JsonValue.Create(value),
                var other => JsonValue.Create(other?.ToString())
            };
        }
        return json;
    }

    private static string CamelCase(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);
}
