using System.Collections.Frozen;
using System.Text;
using System.Text.Json;

namespace Godswar.Server.Application.SystemAlerts;

// IG2 (the admin, "customisable system alert"): one catalogue of every announcement the server sends (system-alerts.json,
// embedded; the editor holds an identical copy) plus the admin's settings from public.system_alert_settings, reloaded hot by
// Infrastructure/SystemAlerts/SystemAlertRuntime.cs. THE EMPTY TABLE IS TODAY'S BEHAVIOUR: an existing alert without a
// row runs its original code path untouched (TryOverride answers false), and every new alert is off until its row says
// enabled. A row only changes the one alert it names.

/// <summary>IG2: ids of the alerts the server code raises (each one is an entry of system-alerts.json).</summary>
internal static class SystemAlertIds
{
    public const string LotteryHint = "lottery_hint";
    public const string WorldBossRespawn = "world_boss_respawn";
    public const string HeraLabyrinth = "hera_labyrinth";
    public const string EventOpening = "event_opening";
    public const string AtlantisClear = "atlantis_clear";
    public const string MedusaClear = "medusa_clear";
    public const string WonderlandClear = "wonderland_clear";
    public const string Marriage = "marriage";
    public const string QuestAppraisal = "quest_appraisal";
    public const string SpringLunarBeast = "spring_lunar_beast";
    public const string TroyBoss = "troy_boss";
    public const string WishingPoolSkillBook = "wishing_pool_skill_book";
    public const string LelantineDonation = "lelantine_donation";
    public const string Limits = "new_alert_limits";

    /// <summary>Every id the server code passes to <see cref="SystemAlerts.TryOverride"/> or <see cref="SystemAlerts.IsOff"/>.</summary>
    public static readonly string[] Existing =
    [
        LotteryHint, WorldBossRespawn, HeraLabyrinth, EventOpening, AtlantisClear, MedusaClear, WonderlandClear, Marriage,
        QuestAppraisal, SpringLunarBeast, TroyBoss, WishingPoolSkillBook, LelantineDonation
    ];
}

/// <summary>IG2: where a new alert comes from (the "hook" of a catalogue entry).</summary>
internal static class SystemAlertHooks
{
    public const string Loot = "loot";
    public const string Forge = "forge";
    public const string Enhance = "enhance";
    public const string HolyStone = "holy_stone";
    public const string GiftPack = "gift_pack";
    public const string WishingPool = "wishing_pool";
    public static readonly string[] All = [Loot, Forge, Enhance, HolyStone, GiftPack, WishingPool];
}

internal static class SystemAlertChannels
{
    public const string Centre = "centre";
    public const string Board = "board";
    public const string Chat = "chat";
    public static readonly string[] All = [Centre, Board, Chat];
}

internal sealed record SystemAlertDefinition(
    string Id,
    string Group,
    string? Hook,
    string Title,
    string Channel,
    string Colour,
    IReadOnlyList<string> Switches,
    IReadOnlyList<string> AllowedChannels,
    IReadOnlyList<string> AllowedFilters,
    IReadOnlyList<string> DefaultChannels,
    string DefaultTemplate,
    SystemAlertFilters DefaultFilters,
    bool NeedsFilter,
    IReadOnlyDictionary<string, string>? ChannelSwitches = null)
{
    public bool IsNew => Group == "new";

    /// <summary>An existing alert the admin may switch off (and re-route when <see cref="AllowedChannels"/> is not empty).</summary>
    public bool IsConfigurableExisting => Group == "existing";
}

/// <summary>Filters of a new alert. Empty set = no restriction; 0 = no minimum.</summary>
internal sealed record SystemAlertFilters(
    FrozenSet<uint> ItemIds,
    FrozenSet<string> Kinds,
    int MinQuality,
    int MaxQuality,
    int MinAttributes,
    int MinAttributeLevel,
    int MinGrade,
    FrozenSet<short> Maps,
    int MinLevel,
    int MaxLevel,
    string Recipients)
{
    public static readonly SystemAlertFilters None = new([], FrozenSet<string>.Empty, 0, 0, 0, 0, 0, [], 0, 0, "everyone");

    // Rarity 1 (Common) is every item, so it is not a filter (review round 1, item 9).
    public bool HasItemOrKindFilter => ItemIds.Count > 0 || Kinds.Count > 0 || MinQuality > 1 || MinAttributes > 0 ||
        MinAttributeLevel > 0;

    internal static SystemAlertFilters Parse(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return None;
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("filters must be a JSON object");
        var ids = new HashSet<uint>();
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        var maps = new HashSet<short>();
        int minQuality = 0, maxQuality = 0, minAttributes = 0, minAttributeLevel = 0, minGrade = 0, minLevel = 0, maxLevel = 0;
        var recipients = "everyone";
        foreach (var property in element.EnumerateObject())
        {
            switch (property.Name)
            {
                case "item_ids":
                    foreach (var value in Array(property)) ids.Add(checked((uint)Whole(value, 1, int.MaxValue, "item_ids")));
                    if (ids.Count > 500) throw new InvalidDataException("item_ids holds more than 500 items");
                    break;
                case "kinds":
                    foreach (var value in Array(property))
                    {
                        var kind = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : throw new InvalidDataException("kinds must be text");
                        if (kind.Length is 0 or > 32) throw new InvalidDataException("a kind must be 1-32 characters");
                        kinds.Add(kind);
                    }
                    break;
                case "maps":
                    foreach (var value in Array(property)) maps.Add((short)Whole(value, 0, 255, "maps"));
                    break;
                case "min_quality": minQuality = Whole(property.Value, 0, 20, property.Name); break;
                case "max_quality": maxQuality = Whole(property.Value, 0, 20, property.Name); break;
                case "min_attributes": minAttributes = Whole(property.Value, 0, 5, property.Name); break;
                case "min_attribute_level": minAttributeLevel = Whole(property.Value, 0, 99, property.Name); break;
                case "min_grade": minGrade = Whole(property.Value, 0, 99, property.Name); break;
                case "min_level": minLevel = Whole(property.Value, 0, 255, property.Name); break;
                case "max_level": maxLevel = Whole(property.Value, 0, 255, property.Name); break;
                case "recipients":
                    recipients = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : "";
                    if (recipients is not ("everyone" or "faction" or "map"))
                        throw new InvalidDataException("recipients must be everyone, faction or map");
                    break;
                default:
                    throw new InvalidDataException($"unknown filter '{property.Name}'");
            }
        }
        if (maxQuality > 0 && minQuality > maxQuality) throw new InvalidDataException("min_quality is above max_quality");
        if (maxLevel > 0 && minLevel > maxLevel) throw new InvalidDataException("min_level is above max_level");
        return new(ids.ToFrozenSet(), kinds.ToFrozenSet(StringComparer.Ordinal), minQuality, maxQuality, minAttributes,
            minAttributeLevel, minGrade, maps.ToFrozenSet(), minLevel, maxLevel, recipients);

        static JsonElement.ArrayEnumerator Array(JsonProperty property) =>
            property.Value.ValueKind == JsonValueKind.Array
                ? property.Value.EnumerateArray()
                : throw new InvalidDataException($"{property.Name} must be a list");

        static int Whole(JsonElement value, int min, int max, string name) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= min && number <= max
                ? number
                : throw new InvalidDataException($"{name} must be a whole number {min}-{max}");
    }
}

/// <summary>One stored row of public.system_alert_settings, validated against the catalogue.</summary>
internal sealed record SystemAlertSetting(
    string Id,
    bool Enabled,
    IReadOnlyList<string>? Channels,
    string? Colour,
    string? Template,
    SystemAlertFilters? Filters,
    int PerMinute,
    int RepeatSeconds);

/// <summary>What a stored row asks of an existing alert: nothing at all, or the same text in other channels.</summary>
internal sealed record SystemAlertOverride(string Id, bool Enabled, IReadOnlyList<string> Channels, string Colour)
{
    public bool Sends(string channel) => Enabled && Channels.Contains(channel);
}

/// <summary>A new-alert event, built by the game code only after <see cref="SystemAlerts.HookOn"/> said yes.</summary>
internal sealed record SystemAlertEvent(
    string Hook,
    int CharacterId,
    string PlayerName,
    byte Camp,
    int PlayerLevel,
    short MapId,
    uint ItemId,
    string ItemName,
    string ItemKind,
    int Quality,
    int Grade,
    int Attributes,
    int MaxAttributeLevel,
    int BeforeQuality = 0,
    int BeforeGrade = 0,
    int BeforeAttributes = 0,
    int BeforeMaxAttributeLevel = 0);

/// <summary>IG2: realm-wide limit for new alerts: at most N a minute, and the same text not again within the repeat time.</summary>
internal sealed class SystemAlertFloodGuard
{
    private readonly object _gate = new();
    private readonly Queue<DateTimeOffset> _sent = new();
    private readonly Dictionary<string, DateTimeOffset> _recent = new(StringComparer.Ordinal);

    public bool Admit(string text, DateTimeOffset now, int perMinute, int repeatSeconds)
    {
        var repeat = TimeSpan.FromSeconds(repeatSeconds);
        lock (_gate)
        {
            while (_sent.Count > 0 && now - _sent.Peek() >= TimeSpan.FromMinutes(1)) _sent.Dequeue();
            foreach (var stale in _recent.Where(p => now - p.Value >= repeat).Select(static p => p.Key).ToArray())
                _recent.Remove(stale);
            if (_sent.Count >= perMinute) return false;
            if (repeat > TimeSpan.Zero && _recent.ContainsKey(text)) return false;
            _sent.Enqueue(now);
            if (repeat > TimeSpan.Zero) _recent[text] = now;
            return true;
        }
    }
}

internal sealed class SystemAlertSnapshot
{
    public static readonly SystemAlertSnapshot Empty = new(FrozenDictionary<string, SystemAlertSetting>.Empty, "empty");

    public SystemAlertSnapshot(FrozenDictionary<string, SystemAlertSetting> rows, string revision,
        IReadOnlyList<string>? skipped = null)
    {
        Rows = rows;
        Skipped = skipped ?? [];
        Revision = revision;
        var hooks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.Values)
            if (row.Enabled && SystemAlerts.Catalogue.TryGetValue(row.Id, out var definition) && definition.IsNew &&
                definition.Hook is { } hook)
                hooks.Add(hook);
        HooksOn = hooks.ToFrozenSet(StringComparer.Ordinal);
        Limits = rows.TryGetValue(SystemAlertIds.Limits, out var limits) ? limits : null;
    }

    public FrozenDictionary<string, SystemAlertSetting> Rows { get; }
    public string Revision { get; }
    public FrozenSet<string> HooksOn { get; }
    public SystemAlertSetting? Limits { get; }

    /// <summary>Rows that were not loaded (unknown id, not editable here, bad value), each with the reason.</summary>
    public IReadOnlyList<string> Skipped { get; }
}

internal static class SystemAlerts
{
    public const string ResourceName = "Godswar.Server.Application.SystemAlerts.system-alerts.json";
    public const int MaximumTemplateLength = 100;

    /// <summary>The coloured centre pop-up's limit (PacketBuilder.CenteredRedAnnouncementMaximumTextLength = 126 - 20).</summary>
    public const int MaximumTextLength = 106;
    public const int DefaultPerMinute = 6;
    public const int DefaultRepeatSeconds = 60;

    private static readonly Lazy<(string Json, FrozenDictionary<string, SystemAlertDefinition> Definitions, string[] QualityNames)>
        Loaded = new(LoadCatalogue);

    private static SystemAlertSnapshot _current = SystemAlertSnapshot.Empty;

    public static string CatalogueJson => Loaded.Value.Json;

    public static FrozenDictionary<string, SystemAlertDefinition> Catalogue => Loaded.Value.Definitions;

    public static SystemAlertSnapshot Current => Volatile.Read(ref _current);

    public static void Install(SystemAlertSnapshot snapshot) => Volatile.Write(ref _current, snapshot);

    public static string QualityName(int quality)
    {
        var names = Loaded.Value.QualityNames;
        return quality > 0 && quality < names.Length ? names[quality] : $"quality {quality}";
    }

    /// <summary>
    /// IG2: false (the caller runs its original code, unchanged) unless the admin stored a row for this existing alert that
    /// switches it off or moves it to other channels.
    /// </summary>
    public static bool TryOverride(string id, out SystemAlertOverride alert)
    {
        alert = null!;
        if (!Current.Rows.TryGetValue(id, out var row) || !Catalogue.TryGetValue(id, out var definition) ||
            !definition.IsConfigurableExisting)
            return false;
        if (!row.Enabled)
        {
            alert = new(id, false, [], definition.Colour);
            return true;
        }
        if (row.Channels is null || definition.AllowedChannels.Count == 0) return false; // on, today's channels
        // Review round 1 item 1: the switch that steers one part of the alert today (board.world_boss_chat_line,
        // board.event_chat_lines, board.lottery_hints) still decides that channel when the alert is moved.
        var channels = definition.ChannelSwitches is { Count: > 0 } switches
            ? row.Channels.Where(c => !switches.TryGetValue(c, out var key) || SwitchOn(key)).ToArray()
            : row.Channels;
        alert = new(id, true, channels, row.Colour ?? definition.Colour);
        return true;
    }

    private static bool SwitchOn(string key) => Godswar.Server.Application.Rates.ServerRates.Current.Get(key) >= 1m;

    /// <summary>IG2: true only when a stored row switches this existing alert off.</summary>
    public static bool IsOff(string id) =>
        Current.Rows.TryGetValue(id, out var row) && !row.Enabled &&
        Catalogue.TryGetValue(id, out var definition) && definition.IsConfigurableExisting;

    /// <summary>IG2: the cheap check every new-alert hook makes before it builds anything.</summary>
    public static bool HookOn(string hook) => Current.HooksOn.Contains(hook);

    /// <summary>The enabled new alerts of one hook whose filters accept the event.</summary>
    public static IEnumerable<(SystemAlertDefinition Definition, SystemAlertSetting Setting)> Matching(SystemAlertEvent alertEvent)
    {
        var snapshot = Current;
        if (!snapshot.HooksOn.Contains(alertEvent.Hook)) yield break;
        foreach (var row in snapshot.Rows.Values)
        {
            if (!row.Enabled || !Catalogue.TryGetValue(row.Id, out var definition) || !definition.IsNew ||
                definition.Hook != alertEvent.Hook)
                continue;
            if (Accepts(definition, row, alertEvent)) yield return (definition, row);
        }
    }

    public static SystemAlertFilters EffectiveFilters(SystemAlertDefinition definition, SystemAlertSetting row)
    {
        // Review round 1 item 4: a stored row is taken as written (a blank field means "any"); the page fills the catalogue
        // defaults in for the admin to keep or clear. Only a preset item list (Golden Gem, Olympian gems, chests) stays when the
        // row names no items, because those items are what the alert is.
        var stored = row.Filters;
        if (stored is null) return definition.DefaultFilters;
        return stored.ItemIds.Count > 0 && definition.AllowedFilters.Contains("item_ids")
            ? stored
            : stored with { ItemIds = definition.DefaultFilters.ItemIds };
    }

    internal static bool Accepts(SystemAlertDefinition definition, SystemAlertSetting row, SystemAlertEvent e)
    {
        var f = EffectiveFilters(definition, row);
        // A "your own list" alert with no item filter at all would announce every pick-up: never send it.
        if (definition.NeedsFilter && !f.HasItemOrKindFilter) return false;
        if (f.ItemIds.Count > 0 && !f.ItemIds.Contains(e.ItemId)) return false;
        if (f.Kinds.Count > 0 && !f.Kinds.Contains(e.ItemKind)) return false;
        if (f.MaxQuality > 0 && e.Quality > f.MaxQuality) return false;
        if (f.Maps.Count > 0 && !f.Maps.Contains(e.MapId)) return false;
        if (f.MinLevel > 0 && e.PlayerLevel < f.MinLevel) return false;
        if (f.MaxLevel > 0 && e.PlayerLevel > f.MaxLevel) return false;
        var after = MeetsThresholds(f, e.Quality, e.Grade, e.Attributes, e.MaxAttributeLevel);
        if (!after) return false;
        if (definition.Hook is not (SystemAlertHooks.Forge or SystemAlertHooks.Enhance or SystemAlertHooks.HolyStone))
            return true;
        // Review round 1 items 2-3: forge, Gear Enhancer and holy stone announce progress only: the item must have gone
        // up this time, and across the threshold (it did not meet the filters before).
        var wentUp = definition.Hook switch
        {
            SystemAlertHooks.Forge => e.Quality > e.BeforeQuality,
            SystemAlertHooks.HolyStone => e.Grade > e.BeforeGrade,
            _ => e.Attributes > e.BeforeAttributes || e.MaxAttributeLevel > e.BeforeMaxAttributeLevel
        };
        return wentUp && !MeetsThresholds(f, e.BeforeQuality, e.BeforeGrade, e.BeforeAttributes, e.BeforeMaxAttributeLevel,
            requireAny: true);
    }

    /// <summary>
    /// The rarity / stone level / attribute minimums together (AND). With <paramref name="requireAny"/> a set of filters
    /// with no minimum at all counts as "not met", so progress with no threshold still announces every step up.
    /// </summary>
    private static bool MeetsThresholds(SystemAlertFilters f, int quality, int grade, int attributes, int attributeLevel,
        bool requireAny = false)
    {
        var any = f.MinQuality > 1 || f.MinGrade > 0 || f.MinAttributes > 0 || f.MinAttributeLevel > 0;
        if (requireAny && !any) return false;
        return (f.MinQuality <= 1 || quality >= f.MinQuality) &&
               (f.MinGrade <= 0 || grade >= f.MinGrade) &&
               (f.MinAttributes <= 0 || attributes >= f.MinAttributes) &&
               (f.MinAttributeLevel <= 0 || attributeLevel >= f.MinAttributeLevel);
    }

    /// <summary>The alert text: printable ASCII, no colour codes, at most 106 characters.</summary>
    public static string Render(string template, SystemAlertEvent e, string mapName)
    {
        var text = new StringBuilder(template)
            .Replace("{player}", e.PlayerName)
            .Replace("{item}", e.ItemName)
            .Replace("{quality}", QualityName(e.Quality))
            .Replace("{attributes}", e.Attributes.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("{grade}", e.Grade.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("{map}", mapName)
            .Replace("{level}", e.PlayerLevel.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ToString();
        return Plain(text, MaximumTextLength);
    }

    /// <summary>Printable ASCII without the client's |cAARRGGBB colour codes, cut to <paramref name="maximum"/>.</summary>
    public static string Plain(string text, int maximum)
    {
        var builder = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '|' && index + 1 < text.Length && (text[index + 1] is 'c' or 'C') && index + 10 <= text.Length)
            {
                index += 9;
                continue;
            }
            builder.Append(text[index] is >= ' ' and <= '~' ? text[index] : '?');
        }
        var plain = builder.ToString().Trim();
        return plain.Length <= maximum ? plain : plain[..(maximum - 3)] + "...";
    }

    /// <summary>Builds and validates a snapshot from raw rows (id, enabled, channels csv, colour, template, filters json).</summary>
    internal static SystemAlertSnapshot Build(
        IEnumerable<(string Id, bool Enabled, string? Channels, string? Colour, string? Template, string Filters)> rows)
    {
        var settings = new Dictionary<string, SystemAlertSetting>(StringComparer.Ordinal);
        var skipped = new List<string>();
        var revision = new StringBuilder();
        foreach (var (id, enabled, channels, colour, template, filters) in rows)
        {
            // Review round 1 item 7: one bad row (an id from an older or newer catalogue, a value the server refuses) is
            // skipped and reported; that alert keeps today's behaviour and every other row still loads.
            SystemAlertSetting setting;
            try
            {
                setting = Validate(id, enabled, channels, colour, template, filters);
            }
            catch (InvalidDataException error)
            {
                skipped.Add($"{id}: {error.Message}");
                revision.Append("skipped:").Append(id).Append('|').Append(filters).Append(';');
                continue;
            }
            if (!settings.TryAdd(id, setting))
            {
                skipped.Add($"{id}: appears twice");
                continue;
            }
            revision.Append(id).Append('|').Append(enabled).Append('|').Append(channels).Append('|').Append(colour)
                .Append('|').Append(template).Append('|').Append(filters).Append(';');
        }
        var hash = settings.Count == 0 && skipped.Count == 0 ? "empty" : Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(revision.ToString())))[..12].ToLowerInvariant();
        return new SystemAlertSnapshot(settings.ToFrozenDictionary(StringComparer.Ordinal), hash, skipped);
    }

    internal static SystemAlertSetting Validate(string id, bool enabled, string? channels, string? colour, string? template,
        string filters)
    {
        try
        {
            return ValidateRow(id, enabled, channels, colour, template, filters);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new InvalidDataException($"alert '{id}': {error.Message}");
        }
    }

    private static SystemAlertSetting ValidateRow(string id, bool enabled, string? channels, string? colour, string? template,
        string filters)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(filters) ? "{}" : filters);
        if (id == SystemAlertIds.Limits)
        {
            var root = document.RootElement;
            int perMinute = DefaultPerMinute, repeat = DefaultRepeatSeconds;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("the flood guard must be a JSON object");
            if (root.TryGetProperty("per_minute", out var p) &&
                (p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out perMinute) || perMinute is < 1 or > 60))
                throw new InvalidDataException("per_minute must be 1-60");
            if (root.TryGetProperty("repeat_seconds", out var r) &&
                (r.ValueKind != JsonValueKind.Number || !r.TryGetInt32(out repeat) || repeat is < 0 or > 3600))
                throw new InvalidDataException("repeat_seconds must be 0-3600");
            return new(id, enabled, null, null, null, null, perMinute, repeat);
        }
        if (!Catalogue.TryGetValue(id, out var definition))
            throw new InvalidDataException($"unknown alert '{id}'");
        if (!definition.IsNew && !definition.IsConfigurableExisting)
            throw new InvalidDataException($"alert '{id}' cannot be changed here");
        IReadOnlyList<string>? list = null;
        if (!string.IsNullOrWhiteSpace(channels))
        {
            var parsed = channels.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal).ToArray();
            var allowed = definition.IsNew ? SystemAlertChannels.All : definition.AllowedChannels;
            if (parsed.Length == 0 || parsed.Any(channel => !allowed.Contains(channel)))
                throw new InvalidDataException($"alert '{id}': channels must be some of {string.Join(", ", allowed)}");
            list = SystemAlertChannels.All.Where(parsed.Contains).ToArray(); // fixed order: centre, board, chat
        }
        if (colour is not null && colour is not ("yellow" or "red" or "green"))
            throw new InvalidDataException($"alert '{id}': colour must be yellow, red or green");
        if (template is not null)
        {
            if (!definition.IsNew) throw new InvalidDataException($"alert '{id}': its text is the game's own");
            if (template.Length is 0 or > MaximumTemplateLength || template.Any(static c => c is < ' ' or > '~') ||
                template.Contains('|'))
                throw new InvalidDataException($"alert '{id}': the text must be 1-{MaximumTemplateLength} plain characters");
        }
        SystemAlertFilters? parsedFilters = null;
        if (definition.IsNew)
        {
            parsedFilters = SystemAlertFilters.Parse(document.RootElement);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    var family = property.Name is "min_level" or "max_level" ? "levels" : property.Name;
                    if (!definition.AllowedFilters.Contains(family))
                        throw new InvalidDataException($"alert '{id}' has no '{property.Name}' filter");
                }
        }
        else if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.EnumerateObject().Any())
        {
            throw new InvalidDataException($"alert '{id}' takes no filters");
        }
        return new(id, enabled, list, colour, template, parsedFilters, DefaultPerMinute, DefaultRepeatSeconds);
    }

    private static (string, FrozenDictionary<string, SystemAlertDefinition>, string[]) LoadCatalogue()
    {
        using var stream = typeof(SystemAlerts).Assembly.GetManifestResourceStream(ResourceName) ??
            throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        return (json, ParseCatalogue(json, out var qualities), qualities);
    }

    internal static FrozenDictionary<string, SystemAlertDefinition> ParseCatalogue(string json, out string[] qualityNames)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        qualityNames = root.GetProperty("quality_names").EnumerateArray().Select(static q => q.GetString() ?? "").ToArray();
        var definitions = new Dictionary<string, SystemAlertDefinition>(StringComparer.Ordinal);
        foreach (var alert in root.GetProperty("alerts").EnumerateArray())
        {
            static IReadOnlyList<string> Strings(JsonElement parent, string name) =>
                parent.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Select(static s => s.GetString() ?? "").ToArray()
                    : [];
            var id = alert.GetProperty("id").GetString()!;
            var group = alert.GetProperty("group").GetString()!;
            var defaults = alert.TryGetProperty("defaults", out var d) ? d : default;
            var definition = new SystemAlertDefinition(
                id,
                group,
                alert.TryGetProperty("hook", out var hook) ? hook.GetString() : null,
                alert.GetProperty("title").GetString()!,
                alert.TryGetProperty("channel", out var channel) ? channel.GetString()! : "",
                alert.TryGetProperty("colour", out var colour) ? colour.GetString()! :
                    defaults.ValueKind == JsonValueKind.Object && defaults.TryGetProperty("colour", out var dc) ? dc.GetString()! : "yellow",
                Strings(alert, "switches"),
                Strings(alert, "channels"),
                Strings(alert, "filters"),
                defaults.ValueKind == JsonValueKind.Object ? Strings(defaults, "channels") : [],
                defaults.ValueKind == JsonValueKind.Object && defaults.TryGetProperty("template", out var t) ? t.GetString()! : "",
                defaults.ValueKind == JsonValueKind.Object && defaults.TryGetProperty("filters", out var f)
                    ? SystemAlertFilters.Parse(f) : SystemAlertFilters.None,
                alert.TryGetProperty("needs_filter", out var needs) && needs.GetBoolean(),
                alert.TryGetProperty("channel_switches", out var cs) && cs.ValueKind == JsonValueKind.Object
                    ? cs.EnumerateObject().ToDictionary(static p => p.Name, static p => p.Value.GetString() ?? "", StringComparer.Ordinal)
                    : null);
            if (!definitions.TryAdd(id, definition)) throw new InvalidDataException($"catalogue lists {id} twice");
        }
        return definitions.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
