using Godswar.Server.Application.SystemAlerts;
using Godswar.Server.Game;

namespace Godswar.Server.ProtocolChecks;

// IG2 System alerts: the empty settings table must be today's behaviour, and the new alerts must stay off and cheap.
// Neutral fixture names only.
internal static class SystemAlertChecks
{
    public const string CheckName =
        "IG2 system alerts: no rows = today's channel, colour and recipients for every alert; rows validated; new alerts off, filtered and flood-guarded";

    // What each existing alert does today (read from its sender; see the inventory in docs/evidence/system-alerts).
    private static readonly (string Id, string Channel, string Colour, string Recipients)[] Today =
    [
        (SystemAlertIds.LotteryHint, "centre+board", "yellow", "Everyone online"),
        (SystemAlertIds.WorldBossRespawn, "centre+chat", "yellow", "The faction whose lands the boss is on (both factions for shared maps)"),
        (SystemAlertIds.HeraLabyrinth, "centre+chat", "yellow", "Everyone online"),
        (SystemAlertIds.EventOpening, "centre+chat", "yellow", "Everyone online (some events only tell one faction)"),
        (SystemAlertIds.AtlantisClear, "centre", "yellow", "Everyone online"),
        (SystemAlertIds.MedusaClear, "centre", "yellow", "The factions of the team that won"),
        (SystemAlertIds.WonderlandClear, "centre", "yellow", "The factions of the players who finished"),
        (SystemAlertIds.Marriage, "centre", "yellow", "Everyone online"),
        (SystemAlertIds.QuestAppraisal, "centre", "green", "Everyone online"),
        (SystemAlertIds.SpringLunarBeast, "board", "yellow", "Everyone online"),
        (SystemAlertIds.TroyBoss, "centre", "green", "Everyone inside that Trojan Expedition"),
        (SystemAlertIds.WishingPoolSkillBook, "client", "client", "Everyone online"),
        (SystemAlertIds.LelantineDonation, "client", "client", "Everyone on the Lelantine Farm map"),
    ];

    public static Task RunAsync()
    {
        var previous = SystemAlerts.Current;
        try
        {
            CheckCatalogue();
            CheckEmptyIsToday();
            CheckExistingRows();
            CheckNewAlerts();
            CheckValidation();
            CheckTextAndFloodGuard();
            CheckReviewRound1();
        }
        finally
        {
            SystemAlerts.Install(previous);
        }
        return Task.CompletedTask;
    }

    private static void CheckCatalogue()
    {
        var catalogue = SystemAlerts.Catalogue;
        Assert(catalogue.Count >= 30, "the catalogue lists every alert");
        foreach (var id in SystemAlertIds.Existing)
            Assert(catalogue.TryGetValue(id, out var d) && d.IsConfigurableExisting, $"{id} is a configurable existing alert");
        foreach (var definition in catalogue.Values.Where(static d => d.IsNew))
        {
            Assert(definition.Hook is not null && SystemAlertHooks.All.Contains(definition.Hook), $"{definition.Id} has a known hook");
            Assert(definition.DefaultTemplate.Length is > 0 and <= SystemAlerts.MaximumTemplateLength, $"{definition.Id} has a default text");
            Assert(definition.DefaultChannels.Count > 0, $"{definition.Id} has default channels");
        }
        foreach (var definition in catalogue.Values.Where(static d => d.Group is "fixed" or "elsewhere" or "reply"))
            Assert(definition.AllowedChannels.Count == 0, $"{definition.Id} cannot be re-routed here");
        foreach (var (id, channel, colour, _) in Today)
        {
            var d = catalogue[id];
            Assert(d.Channel == channel && d.Colour == colour, $"{id} catalogue says today's {channel} / {colour}");
        }
        // Client-built lines (the text comes from the client's own tables) and instance-only lines are on/off only.
        Assert(catalogue[SystemAlertIds.WishingPoolSkillBook].AllowedChannels.Count == 0, "the skill book line is on/off only");
        Assert(catalogue[SystemAlertIds.LelantineDonation].AllowedChannels.Count == 0, "the farm donation line is on/off only");
        Assert(catalogue[SystemAlertIds.TroyBoss].AllowedChannels.Count == 0, "the Troy line is on/off only");
    }

    private static void CheckEmptyIsToday()
    {
        SystemAlerts.Install(SystemAlertSnapshot.Empty);
        foreach (var definition in SystemAlerts.Catalogue.Values)
        {
            Assert(!SystemAlerts.TryOverride(definition.Id, out _), $"{definition.Id}: no row runs today's code path");
            Assert(!SystemAlerts.IsOff(definition.Id), $"{definition.Id}: no row is never off");
        }
        foreach (var hook in SystemAlertHooks.All)
            Assert(!SystemAlerts.HookOn(hook), $"new hook {hook} is off with no rows");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 4259)).Any(), "no new alert matches with no rows");
        // A built-but-empty snapshot (the table exists with no rows) is the same.
        var empty = SystemAlerts.Build([]);
        Assert(empty.Rows.Count == 0 && empty.HooksOn.Count == 0 && empty.Revision == "empty", "an empty table builds the empty snapshot");
    }

    private static void CheckExistingRows()
    {
        // Switched off.
        Install(("lottery_hint", false, null, null, null, "{}"));
        Assert(SystemAlerts.TryOverride(SystemAlertIds.LotteryHint, out var off) && !off.Enabled, "a row can switch an alert off");
        Assert(!off.Sends(SystemAlertChannels.Centre) && !off.Sends(SystemAlertChannels.Board), "an off alert sends nothing");
        Assert(!SystemAlerts.TryOverride(SystemAlertIds.Marriage, out _), "a row only changes the alert it names");

        // On with no channels = today's path.
        Install(("marriage", true, null, null, null, "{}"));
        Assert(!SystemAlerts.TryOverride(SystemAlertIds.Marriage, out _), "on with no channels keeps today's path");

        // Moved to the board and chat; the colour stays the alert's own unless set.
        Install(("quest_appraisal", true, "chat,board", null, null, "{}"));
        Assert(SystemAlerts.TryOverride(SystemAlertIds.QuestAppraisal, out var moved) && moved.Enabled, "a row can move an alert");
        Assert(moved.Channels.SequenceEqual(["board", "chat"]) && moved.Colour == "green", "channels in fixed order, own colour kept");
        Install(("hera_labyrinth", true, "centre", "red", null, "{}"));
        Assert(SystemAlerts.TryOverride(SystemAlertIds.HeraLabyrinth, out var red) && red.Colour == "red", "the pop-up colour can change");

        // On/off-only alerts.
        Install(("troy_boss", false, null, null, null, "{}"), ("wishing_pool_skill_book", true, null, null, null, "{}"));
        Assert(SystemAlerts.IsOff(SystemAlertIds.TroyBoss), "Troy line can be switched off");
        Assert(!SystemAlerts.IsOff(SystemAlertIds.WishingPoolSkillBook), "the skill book line stays on with an on row");
        Refused(("troy_boss", true, "board", null, null, "{}"), "the Troy line cannot be re-routed");
        Refused(("wishing_pool_skill_book", true, "chat", null, null, "{}"), "the client-built skill book line cannot be re-routed");
        Refused(("gm_announce", false, null, null, null, "{}"), "a GM announcement cannot be switched off here");
        Refused(("population_line", false, null, null, null, "{}"), "an alert edited elsewhere is refused");
        Refused(("lottery_hint", true, "centre", null, "my text", "{}"), "an existing alert keeps the game's own text");
        Refused(("lottery_hint", true, null, null, null, "{\"maps\":[1]}"), "an existing alert takes no filters");

        // The master switch of the world boss notice still wins: a row only decides where an ON alert goes (the sender
        // checks event.world_boss_notice before it asks the row).
    }

    private static void CheckNewAlerts()
    {
        // Golden Gem: preset item, everyone, board.
        Install(("drop_golden_gem", true, null, null, null, "{}"));
        Assert(SystemAlerts.HookOn(SystemAlertHooks.Loot) && !SystemAlerts.HookOn(SystemAlertHooks.Forge), "only the loot hook is on");
        Assert(SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 4259)).Single().Definition.Id == "drop_golden_gem", "the gem matches");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 4260)).Any(), "another item does not");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.GiftPack, 4259)).Any(), "another hook does not");

        // A new alert switched off by its row is off.
        Install(("drop_golden_gem", false, "centre", null, null, "{}"));
        Assert(!SystemAlerts.HookOn(SystemAlertHooks.Loot), "a new alert with enabled = false stays off");

        // Filters: maps and levels narrow; preset items cannot be widened.
        Install(("drop_god_gem", true, null, null, null, "{\"maps\":[5],\"min_level\":100,\"recipients\":\"faction\"}"));
        Assert(SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 4910, map: 5, level: 120)).Any(), "map 5, level 120 matches");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 4910, map: 6, level: 120)).Any(), "another map does not");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 4910, map: 5, level: 99)).Any(), "a lower level does not");
        Refused(("drop_god_gem", true, null, null, null, "{\"item_ids\":[1]}"), "a preset item list cannot be replaced");

        // Your own list never fires without an item, kind, rarity or attribute filter.
        Install(("drop_rare_item", true, null, null, null, "{\"maps\":[5]}"));
        Assert(SystemAlerts.HookOn(SystemAlertHooks.Loot) && !SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 1, map: 5)).Any(),
            "an unfiltered own list announces nothing");
        Install(("drop_rare_item", true, null, null, null, "{\"kinds\":[\"weapon\"],\"min_quality\":7}"));
        Assert(SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 1, kind: "weapon", quality: 7)).Any(), "kind + rarity matches");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 1, kind: "weapon", quality: 6)).Any(), "lower rarity does not");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 1, kind: "ring", quality: 9)).Any(), "another kind does not");

        // Attributes: the page saves the catalogue's 4 unless the admin clears it.
        Install(("drop_four_attributes", true, null, null, null, "{\"min_attributes\":4}"));
        Assert(SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 1, attributes: 4)).Any(), "4 attributes match");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 1, attributes: 3)).Any(), "3 attributes do not");

        // Forge rarity and holy stone level.
        Install(("forge_quality", true, null, null, null, "{\"min_quality\":10}"), ("holy_stone_level", true, null, null, null, "{\"min_grade\":9}"));
        Assert(SystemAlerts.Matching(Event(SystemAlertHooks.Forge, 1, quality: 10) with { BeforeQuality = 9 }).Any(),
            "forge to rarity 10 matches the default");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Forge, 1, quality: 9) with { BeforeQuality = 8 }).Any(), "rarity 9 does not");
        Assert(SystemAlerts.Matching(Event(SystemAlertHooks.HolyStone, 9030, grade: 9) with { BeforeGrade = 8 }).Any(), "stone level 9 matches");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.HolyStone, 9030, grade: 8) with { BeforeGrade = 7 }).Any(), "stone level 8 does not");
    }

    private static void CheckReviewRound1()
    {
        var rates = Godswar.Server.Application.Rates.ServerRates.Current;
        try
        {
            // Item 1: the sub-switch still decides its channel on the moved path.
            Install(("world_boss_respawn", true, "centre,chat", null, null, "{}"), ("lottery_hint", true, "centre,board", null, null, "{}"));
            Godswar.Server.Application.Rates.ServerRates.Install(Godswar.Server.Application.Rates.ServerRatesSnapshot.Create(
                [KeyValuePair.Create("board.world_boss_chat_line", 0m), KeyValuePair.Create("board.lottery_hints", 0m)],
                1, DateTimeOffset.UtcNow, "check", "test"));
            Assert(SystemAlerts.TryOverride(SystemAlertIds.WorldBossRespawn, out var boss) && boss.Channels.SequenceEqual(["centre"]),
                "world_boss_chat_line = 0 drops the chat line of a moved world boss alert");
            Assert(SystemAlerts.TryOverride(SystemAlertIds.LotteryHint, out var lottery) && lottery.Channels.SequenceEqual(["centre"]),
                "lottery_hints = 0 drops the board copy of a moved lottery hint");
            Godswar.Server.Application.Rates.ServerRates.Install(Godswar.Server.Application.Rates.ServerRatesSnapshot.Create(
                [KeyValuePair.Create("board.world_boss_chat_line", 1m)], 2, DateTimeOffset.UtcNow, "check", "test"));
            Assert(SystemAlerts.TryOverride(SystemAlertIds.WorldBossRespawn, out boss) && boss.Channels.SequenceEqual(["centre", "chat"]),
                "with the switch on the chat line stays");
        }
        finally
        {
            Godswar.Server.Application.Rates.ServerRates.Install(rates);
        }

        // Item 2: forge announces only when rarity went up across the threshold.
        Install(("forge_quality", true, null, null, null, "{\"min_quality\":10}"));
        Assert(SystemAlerts.Matching(Event(SystemAlertHooks.Forge, 1, quality: 10) with { BeforeQuality = 9 }).Any(), "9 -> 10 announces");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Forge, 1, quality: 10) with { BeforeQuality = 10 }).Any(),
            "a grade forge on gear that is already Mystic does not");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Forge, 1, quality: 11) with { BeforeQuality = 10 }).Any(),
            "10 -> 11 was already past the threshold");
        Install(("forge_quality", true, null, null, null, "{}"));
        Assert(SystemAlerts.Matching(Event(SystemAlertHooks.Forge, 1, quality: 3) with { BeforeQuality = 2 }).Any() &&
               !SystemAlerts.Matching(Event(SystemAlertHooks.Forge, 1, quality: 3) with { BeforeQuality = 3 }).Any(),
            "with the rarity box cleared every step up announces, no change does not");

        // Item 3 + 4: Gear Enhancer: count AND level, crossing only.
        Install(("enhance_attributes", true, null, null, null, "{\"min_attributes\":5}"));
        Assert(SystemAlerts.Matching(Event(SystemAlertHooks.Enhance, 1, attributes: 5) with { BeforeAttributes = 4 }).Any(), "4 -> 5 attributes");
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Enhance, 1, attributes: 5) with { BeforeAttributes = 5 }).Any(),
            "enhancing gear that already has 5 attributes does not");
        Install(("enhance_attributes", true, null, null, null, "{\"min_attributes\":4,\"min_attribute_level\":10}"));
        var both = Event(SystemAlertHooks.Enhance, 1, attributes: 4) with { MaxAttributeLevel = 10, BeforeAttributes = 4, BeforeMaxAttributeLevel = 9 };
        Assert(SystemAlerts.Matching(both).Any(), "count AND level met now, not before");
        Assert(!SystemAlerts.Matching(both with { Attributes = 3, BeforeAttributes = 3 }).Any(), "level alone is not enough (AND)");

        // Item 4: a blank field means any (the catalogue default is not added back).
        Install(("drop_four_attributes", true, null, null, null, "{\"kinds\":[\"weapon\"]}"));
        Assert(SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 1, kind: "weapon", attributes: 0)).Any(),
            "with the attribute box cleared any weapon matches");
        Install(("drop_four_attributes", true, null, null, null, "{}"));
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 1, attributes: 5)).Any(),
            "with every box cleared it needs a filter and sends nothing");

        // Item 9: rarity at least Common is every item, so it is no filter.
        Install(("drop_rare_item", true, null, null, null, "{\"min_quality\":1}"));
        Assert(!SystemAlerts.Matching(Event(SystemAlertHooks.Loot, 1)).Any(), "rarity >= Common alone announces nothing");
    }

    private static void CheckValidation()
    {
        Refused(("nothing_here", true, null, null, null, "{}"), "an unknown alert id");
        Refused(("drop_golden_gem", true, "popup", null, null, "{}"), "an unknown channel");
        Refused(("drop_golden_gem", true, "board", "blue", null, "{}"), "an unknown colour");
        Refused(("drop_golden_gem", true, "board", null, "with a |cFFFF0000 colour", "{}"), "colour codes in the text");
        Refused(("drop_golden_gem", true, "board", null, new string('x', 101), "{}"), "a text over 100 characters");
        Refused(("drop_golden_gem", true, null, null, null, "{\"kinds\":[\"weapon\"]}"), "a filter the alert does not offer");
        Refused(("drop_rare_item", true, null, null, null, "{\"wat\":1}"), "an unknown filter");
        Refused(("drop_rare_item", true, null, null, null, "{\"min_quality\":21}"), "rarity above 20");
        Refused(("drop_rare_item", true, null, null, null, "{\"min_level\":90,\"max_level\":80}"), "levels the wrong way round");
        Refused(("drop_rare_item", true, null, null, null, "{\"recipients\":\"guild\"}"), "unknown recipients");
        Refused((SystemAlertIds.Limits, true, null, null, null, "{\"per_minute\":0}"), "a flood guard of 0 a minute");
        Refused((SystemAlertIds.Limits, true, null, null, null, "{\"per_minute\":61}"), "a flood guard over 60 a minute");
        var twice = SystemAlerts.Build([("marriage", false, null, null, null, "{}"), ("marriage", true, null, null, null, "{}")]);
        Assert(twice.Rows.Count == 1 && !twice.Rows["marriage"].Enabled && twice.Skipped.Count == 1, "the second copy of a row is skipped");
        // Review round 1 item 7: one bad row does not block the others.
        var mixed = SystemAlerts.Build([("an_alert_from_a_newer_page", true, null, null, null, "{}"),
            ("gm_announce", false, null, null, null, "{}"), ("marriage", false, null, null, null, "{}"),
            (SystemAlertIds.Limits, true, null, null, null, "{\"per_minute\":\"6\"}")]);
        Assert(mixed.Rows.Count == 1 && mixed.Rows.ContainsKey("marriage") && mixed.Skipped.Count == 3 && mixed.Limits is null,
            "unknown, not-editable and bad rows are skipped; the good row loads");
        // Review round 1 item 8: a flood guard stored as text is refused as content, never a crash.
        Refused((SystemAlertIds.Limits, true, null, null, null, "{\"per_minute\":\"6\"}"), "a flood guard number stored as text");
        Refused((SystemAlertIds.Limits, true, null, null, null, "[1]"), "a flood guard that is not an object");
        Install((SystemAlertIds.Limits, true, null, null, null, "{\"per_minute\":2,\"repeat_seconds\":0}"));
        Assert(SystemAlerts.Current.Limits is { PerMinute: 2, RepeatSeconds: 0 }, "the flood guard row loads");
    }

    private static void CheckTextAndFloodGuard()
    {
        var e = Event(SystemAlertHooks.Forge, 1, quality: 10) with { PlayerName = "Testhero", ItemName = "Test Helm" };
        Assert(SystemAlerts.Render("{player} forged {item} to {quality}!", e, "Nemea") == "Testhero forged Test Helm to Mystic!",
            "placeholders fill in");
        Assert(SystemAlerts.Render("{player} on {map} at {level}", e, "Nemea") == "Testhero on Nemea at 120", "map and level fill in");
        Assert(SystemAlerts.Plain("|cffDC143C'Title'|cFFFFFFFF won", 106) == "'Title' won", "colour codes are stripped for board and chat");
        Assert(SystemAlerts.Plain(new string('a', 200), 50).Length == 50, "long text is cut");
        Assert(GameSessionRegistry.SystemAlertMapName(5) == "Nemea" && GameSessionRegistry.SystemAlertMapName(250) == "map 250",
            "map names");

        var guard = new SystemAlertFloodGuard();
        var now = DateTimeOffset.UnixEpoch.AddDays(1);
        Assert(guard.Admit("a", now, 2, 60) && !guard.Admit("a", now.AddSeconds(1), 2, 60), "the same text is not repeated");
        Assert(guard.Admit("b", now.AddSeconds(2), 2, 60) && !guard.Admit("c", now.AddSeconds(3), 2, 60), "at most 2 a minute");
        Assert(guard.Admit("c", now.AddSeconds(61), 2, 60), "the minute rolls over");
        Assert(guard.Admit("a", now.AddSeconds(62), 3, 60), "the repeat time passes");
    }

    private static SystemAlertEvent Event(string hook, uint item, short map = 1, int level = 120, string kind = "consume item",
        int quality = 1, int grade = 1, int attributes = 0) =>
        new(hook, 1, "Testhero", 1, level, map, item, "Test item", kind, quality, grade, attributes, 0);

    private static void Install(params (string, bool, string?, string?, string?, string)[] rows) =>
        SystemAlerts.Install(SystemAlerts.Build(rows));

    private static void Refused((string, bool, string?, string?, string?, string) row, string what)
    {
        // A refused row is skipped by Build (the rest still load) and refused by Validate.
        var built = SystemAlerts.Build([row]);
        Assert(built.Rows.Count == 0 && built.Skipped.Count == 1, "skipped: " + what);
        try
        {
            SystemAlerts.Validate(row.Item1, row.Item2, row.Item3, row.Item4, row.Item5, row.Item6);
        }
        catch (InvalidDataException)
        {
            return;
        }
        catch (System.Text.Json.JsonException)
        {
            return;
        }
        throw new InvalidOperationException("Assertion failed: refused " + what);
    }

    private static void Assert(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed: " + what);
    }
}
